// The demonstration opened at one part of the admin, for the website's docs: `index.html?scene=media` and so on. A scene
// is a world and a path. The journal is the start page's demonstration (demo/host.ts, with its working preview); the
// library is the stories' content (testing/fixtures.ts), which covers every section, and has no preview pane. Opened
// with a scene the demonstration hides its switch. scripts/admin-demo-shots.mjs captures the docs' screenshots from these.
import type { JsonValue } from "@aronia-cms/client";
import { canonical, type JsonObject } from "../src/model/diff.js";
import { applyAsPatch, type Change, type ListOp } from "../src/model/patch.js";
import { leaseAnswer, withOthers } from "../testing/live.js";
import type { Answer, Call, Handler, Json } from "../testing/fakeHost.js";
import type { FormsOptions } from "../testing/formsFixtures.js";
import { accessOf, hasWords } from "../testing/fakeHost.js";
import {
  ago,
  approvers,
  assetHost,
  assetIds,
  assetManifest,
  assetRows,
  changesetHost,
  changesetRecords,
  changesetView,
  changesets,
  connectionList,
  editorHost,
  fixtureAvi,
  fixtureMediaDataUrl,
  fixturePlayableType,
  fixtureWav,
  fixtureWebm,
  ids,
  libraryHost,
  mediaAnswer,
  notInTree,
  passkeyList,
  people,
  peopleHost,
  peopleRows,
  systemHost,
  treeLevel,
  typeList,
  type ChangesetOptions,
} from "../testing/fixtures.js";
import { createPeopleHost } from "./people.js";
import { createSettingsHost, type SettingsState } from "./settings.js";
import { createRedirectStore } from "../testing/redirectFixtures.js";
import { createDemoStatistics, statisticsOperations, withRedirects } from "./statistics.js";
import { createDemoForms, demoFormEntries, formTypeDef, formsOperations, withFormType } from "./forms.js";
import { formIds } from "../testing/formsFixtures.js";
import { createSystemHost } from "./system.js";
import { comparePath, editorPath } from "./DemoSwitch.js";
import { assistantChangeset, assistantChangesetView, assistantConfig, shortenTurn } from "../testing/assistantFixtures.js";
import { scriptTurn } from "../testing/assistantScript.js";
import { photos } from "./photos.js";

export const assistantWorldConfig = assistantConfig;

/** The library's seeded photos: uploads.file serves them in place of the drawn test thumbnails. */
const demoPhotos: { [sha: string]: string } = {
  ["a1".repeat(32)]: photos.lake,
  ["a2".repeat(32)]: photos.loaf,
  ["a3".repeat(32)]: photos.garlic,
  ["a4".repeat(32)]: photos.chisel,
};

const BASE = "/api/authoring/v1";

export type World = "journal" | "library" | "library-closed" | "assistant";
export interface Scene {
  world: World;
  /** The admin path it opens at, after /admin. */
  path: string;
  /** Others work in the same article. */
  others?: boolean;
  /** Forms host options for a scene that shows one of the inbox's states. */
  forms?: FormsOptions;
}

const library = (path: string): Scene => ({ world: "library", path });

export const scenes = {
  home: library("/"),
  tree: library("/content"),
  editor: { world: "journal", path: `${editorPath}&field=summary` },
  presence: { world: "journal", path: `${editorPath}&field=summary`, others: true },
  write: { world: "journal", path: `${editorPath}&mode=edit` },
  compare: { world: "journal", path: comparePath },
  comments: { world: "journal", path: `${editorPath}&mode=browse` },
  preview: { world: "journal", path: "/preview?site=journal&layer=shared&path=/journal/spring-hours&locale=en" },
  assistant: { world: "assistant", path: "/" },
  changesets: library("/changesets"),
  review: library(`/changesets/${changesets.newsletter}`),
  redirects: library("/content/types/redirect"),
  media: library("/assets"),
  "media-list": library("/assets?view=list"),
  asset: library(`/entries/${assetIds.blossom}`),
  people: library("/people"),
  forms: library("/forms"),
  "forms-closed": { world: "library-closed", path: `/forms/${formIds.contact}` },
  "forms-email-failed": { world: "library", path: `/forms/${formIds.contact}`, forms: { emailFailure: "sendFailed", failedRecipients: 2 } },
  "forms-no-sender": { world: "library", path: `/forms/${formIds.contact}/recipients`, forms: { emailSender: false } },
  statistics: library("/statistics"),
  "statistics-pages": library("/statistics/pages"),
  handlers: library("/system/handlers"),
  webhooks: library("/system/webhooks"),
  jobs: library("/system/jobs"),
} satisfies { [name: string]: Scene };

export type SceneName = keyof typeof scenes;

/** The scene the address names (`?scene=`), or null for the start page's demonstration. */
export function sceneOf(search: string): Scene | null {
  const name = new URLSearchParams(search).get("scene");
  return name !== null && Object.hasOwn(scenes, name) ? scenes[name as SceneName] : null;
}

type Body = { [key: string]: Json };
type Row = Body;

const bodyOf = (answer: Answer): Body | null => (answer?.status === 200 && answer.body !== null && typeof answer.body === "object" && !Array.isArray(answer.body) ? answer.body : null);
const ok = (body: Json, token?: string): Answer => ({ status: 200, body, ...(token === undefined ? {} : { headers: { "aronia-confirm-token": token } }) });
const changesBetween = (before: Body, after: Body): Body[] =>
  [...new Set([...Object.keys(before), ...Object.keys(after)])]
    .filter((key) => canonical((before[key] ?? null) as JsonValue) !== canonical((after[key] ?? null) as JsonValue))
    .map((path) => ({ path, before: before[path] ?? null, after: after[path] ?? null }));

/** A fixture entry's host, with what the visitor changes and publishes kept in memory (the fixtures answer reads only). */
interface Editable {
  (call: Call): Answer | Promise<Answer>;
  /** Moves what was typed in the shared draft into a changeset, or these parts of it. */
  moveInto: (changeset: string, parts?: readonly string[]) => void;
}

function editable(host: Handler, id: string, onChange?: (what: "saved" | "published") => void): Editable {
  const parts = new Map<string, { fields: Body; published: Body; revision: number; at: string; status: string }>();
  const moveInto = (changeset: string, named?: readonly string[]) => {
    for (const [key, part] of [...parts]) {
      if (!key.startsWith("null|") || (named !== undefined && !named.includes(key.slice(5)))) continue;
      parts.set(`${changeset}${key.slice(4)}`, part);
      parts.delete(key);
    }
  };
  /** The shared draft in each language: what was written here, or the edit a fixture says it has by its status. */
  const draftsOf = async (call: Call): Promise<Answer> => {
    const read = async (locale: string | null) => bodyOf(await answer({ ...call, method: "GET", path: `${BASE}/entries/${id}${locale === null ? "" : `?locale=${locale}`}`, body: null }));
    const first = await read(null);
    if (first === null) return undefined;
    const locales = ((first["sys"] as Body)["locales"] ?? []) as string[];
    const items: Json[] = [];
    for (const locale of locales.length > 0 ? locales : [null]) {
      const sys = ((await read(locale))?.["sys"] ?? {}) as Body;
      if (sys["status"] === "changed" || sys["status"] === "unpublished") items.push({ changeset: null, locale, revision: sys["revision"] ?? 1, changedFields: ["title"], conflicts: 0, updatedBy: people.ola, updatedAt: sys["updatedAt"] ?? ago(5) });
    }
    return ok({ entry: id, items, changes: [] });
  };
  const answer = async (call: Call): Promise<Answer> => {
    const url = new URL(call.path, "https://library.example.com");
    const rest = url.pathname.slice(`${BASE}/entries/${id}`.length);
    if (rest === "/drafts" && call.method === "GET") return draftsOf(call);
    const named = rest === "/publish" ? ((call.body ?? {}) as Body)["locales"] : undefined;
    if (Array.isArray(named) && named.length > 0) {
      // Each language by itself, put together as one answer.
      const { locales: _, ...own } = call.body as Body;
      const answers: Body[] = [];
      for (const at of named as string[]) {
        const one = await answer({ ...call, body: { ...own, locale: at } });
        if (one?.status !== 200) return one;
        answers.push(bodyOf(one)!);
      }
      const going = (named as string[]).filter((_, i) => (answers[i]!["changes"] as Json[]).length > 0);
      const published: Json = going.length === 0 ? null : { version: "v2", number: 2, routes: [], parts: going.map((at) => ({ locale: at, version: "v2", number: 2 })), locales: going };
      const all = { ...answers[0]!, changes: answers.flatMap((a) => a["changes"] as Json[]), warnings: going.length === 0 ? (answers[0]!["warnings"] ?? []) : [], published, unchanged: going.length === 0 };
      return ok(all, url.searchParams.get("dryRun") === "true" ? "ct_publish" : undefined);
    }
    const reads = call.method === "GET";
    const body = (call.body ?? {}) as Body;
    const locale = (reads ? url.searchParams.get("locale") : body["locale"]) ?? null;
    const changeset = (reads ? url.searchParams.get("changeset") : body["changeset"]) ?? null;
    // A publish names no language: it publishes the one that was written.
    const written = rest === "/publish" && changeset === null && locale === null ? [...parts.keys()].find((k) => k.startsWith("null|") && parts.get(k)?.status === "changed") : undefined;
    const key = written ?? `${String(changeset)}|${String(locale)}`;
    const part = parts.get(key);
    if (!(rest === "" && (reads || call.method === "PATCH")) && rest !== "/publish" && !(rest === "/diff" && part)) return host(call);

    const query = new URLSearchParams({ ...(typeof locale === "string" ? { locale } : {}), ...(typeof changeset === "string" ? { changeset } : {}) });
    const entry = bodyOf(await host({ ...call, method: "GET", path: `${BASE}/entries/${id}?${query}`, body: null }));
    if (entry === null) return undefined;
    const now = part ?? { fields: entry["fields"] as Body, published: entry["fields"] as Body, revision: (entry["sys"] as Body)["revision"] as number, at: "", status: "" };
    const view = (p: typeof now): Json => (p.at === "" ? entry : { ...entry, sys: { ...(entry["sys"] as Body), revision: p.revision, updatedAt: p.at, status: p.status }, fields: p.fields });
    if (rest === "" && reads) return ok(view(now));
    if (rest === "/diff") return ok({ entry: id, type: entry["type"] ?? null, from: "published", to: "draft", parts: [{ locale, before: true, after: true, changes: changesBetween(now.published, now.fields) }] });

    const dryRun = url.searchParams.get("dryRun") === "true";
    const typed = changesBetween(now.published, now.fields);
    // A fixture with an unpublished edit says so only by its status: one never published publishes everything it has, a
    // changed one its first text beside the address.
    const status = part === undefined ? (entry["sys"] as Body)["status"] : null;
    const texts = Object.keys(now.fields).filter((f) => f !== "slug");
    const pending = status === "unpublished" ? texts : status === "changed" ? texts.slice(0, 1) : [];
    const changes = typed.length > 0 ? typed : pending.map((path): Body => ({ path, before: null, after: now.fields[path] ?? null }));
    if (rest === "/publish") {
      const next = { ...now, published: now.fields, at: ago(0), status: "published" };
      if (!dryRun) {
        parts.set(key, next);
        onChange?.("published");
      }
      const warnings: Json = changes.length === 0 ? [{ code: "nothingToPublish", path: null, message: "The entry is published as it is.", count: null, entries: null }] : [];
      return ok({ entry: view(next), draft: null, changes, sideEffects: [], warnings, links: { preview: null, admin: null, live: null }, undo: null }, dryRun ? "ct_publish" : undefined);
    }
    const patch = body as { set?: { [path: string]: JsonValue }; unset?: string[]; ops?: ListOp[] };
    const edits: Change[] = [
      ...Object.entries(patch.set ?? {}).map(([path, value]): Change => ({ kind: "set", path, value, base: undefined })),
      ...(patch.unset ?? []).map((path): Change => ({ kind: "unset", path, value: null, base: undefined })),
      ...(patch.ops ?? []).map((op): Change => ({ kind: "op", op })),
    ];
    const next = { ...now, fields: applyAsPatch(now.fields as JsonObject, edits) as Body, revision: now.revision + 1, at: ago(0), status: "changed" };
    if (!dryRun) {
      parts.set(key, next);
      if (changeset === null) onChange?.("saved");
    }
    return ok({ entry: view(next), draft: { revision: next.revision, changedFields: changesBetween(next.published, next.fields).map((c) => c["path"] ?? null), conflicts: [] }, warnings: [] });
  };
  return Object.assign(answer, { moveInto });
}

/** Every changeset the fixtures know (and any made here), each with its own page, and what the visitor decides about them kept in memory. */
function changesetPages(shared: { find: (entry: string) => ListedRow | undefined; moveInto: (entry: string, changeset: string, parts?: readonly string[]) => void; published: (entry: string) => void }): (call: Call) => Promise<Answer> {
  /** The entries moved into the changesets made here. */
  const moved = new Map<string, { row: ListedRow; created: boolean }[]>();
  const movedEntries = (id: string): Json[] =>
    (moved.get(id) ?? []).map(({ row, created }) => ({ id: row.id, type: row.type, title: row.title, created, parts: [{ locale: row.locale, revision: 1, changedFields: [], conflicts: [] }], changes: [] }));
  const decided = new Map<string, { options: ChangesetOptions; comment: string | null; at: string }>();
  const created = new Map<string, Row>();
  const overrides = new Map<string, { title?: string; description?: string | null }>();
  /** What was taken out of the fixtures' changesets, and when they publish and at which version, once that changed. */
  const takenOut = new Map<string, Set<string>>();
  const rows = new Map<string, { version: number; publishAt: string | null }>();
  let nextId = 0;
  const now = (): string => new Date().toISOString();
  const copy = <T extends Json>(value: T): T => JSON.parse(JSON.stringify(value)) as T;
  const after: { [action: string]: ChangesetOptions } = {
    "request-review": { state: "in_review" },
    approve: { state: "approved", approved: true },
    reject: { state: "open", rejected: true },
    publish: { state: "published" },
    schedule: { state: "scheduled" },
    unschedule: { state: "open" },
    abandon: { state: "abandoned" },
  };
  const author = { kind: "user", id: people.ola.id, client: null, name: people.ola.name };
  const emptyReview = (id: string, state: string, decision?: { options: ChangesetOptions; comment: string | null; at: string }): Row => {
    const by = (a: { kind: string; id: string; client: string | null; name?: string | null }) => ({ kind: a.kind, id: a.id, client: a.client, name: a.name ?? null });
    const requested = state === "in_review" || state === "approved" || state === "scheduled" || state === "published" || decision?.options.rejected === true;
    const approvals = decision?.options.approved === true ? [{ by: by(people.ola), at: decision.at, method: "passkey", contentHash: "c0ffee", current: true, comment: decision.comment }] : [];
    const rejected = decision?.options.rejected === true ? { by: by(people.ola), at: decision.at, contentHash: "c0ffee", comment: decision.comment } : null;
    const history: Json[] = [];
    if (requested) history.push({ kind: "requested", by: by(author), at: ago(50), contentHash: "c0ffee", method: null, comment: null });
    if (approvals.length > 0) history.push({ kind: "approved", by: by(people.ola), at: decision!.at, contentHash: "c0ffee", method: "passkey", comment: decision!.comment });
    if (rejected) history.push({ kind: "rejected", by: by(people.ola), at: decision!.at, contentHash: "c0ffee", method: null, comment: decision!.comment });
    return {
      requested: requested ? { by: by(author), at: ago(50), contentHash: "c0ffee", comment: null } : null,
      approvals,
      rejected,
      approved: decision?.options.approved === true,
      approvalStale: false,
      approvalPath: `/admin/changesets/${id}`,
      history,
      authors: [{ ...author, agent: false, firstAt: ago(0) }],
      ...(state === "open" || state === "in_review" ? { approvers } : {}),
    };
  };

  /** The changeset as decided: the fixtures' approval and rejection carry words and a time of their own. */
  const viewOf = (id: string): Row => {
    const decision = decided.get(id);
    const record = created.get(id);
    const over = overrides.get(id);
    if (record !== undefined) {
      const state = decision?.options.state ?? (record["state"] as string);
      return {
        ...record,
        ...(over?.title !== undefined ? { title: over.title } : {}),
        ...(over?.description !== undefined ? { description: over.description } : {}),
        state,
        failure: null,
        entries: movedEntries(id),
        conflicts: 0,
        review: emptyReview(id, state, decision),
      };
    }
    const view: Row = { ...changesetView(id, decision?.options), ...rows.get(id) };
    const out = takenOut.get(id);
    if (out) Object.assign(view, { entries: (view["entries"] as Body[]).filter((e) => !out.has(String(e["id"]))), contentHash: `c0ffee-${out.size}` });
    if (over?.title !== undefined) view["title"] = over.title;
    if (over?.description !== undefined) view["description"] = over.description;
    if (!decision?.options.approved && !decision?.options.rejected) return view;
    const review = view["review"] as Body;
    const own = (step: Json): Json => ({ ...(step as Body), at: decision.at, comment: decision.comment });
    return {
      ...view,
      review: {
        ...review,
        approvals: (review["approvals"] as Json[]).map(own),
        rejected: review["rejected"] ? own(review["rejected"]) : null,
        history: (review["history"] as Json[]).map((step) => ((step as Body)["kind"] === "requested" ? step : own(step))),
      },
    };
  };

  return async (call) => {
    const url = new URL(call.path, "https://library.example.com");
    const path = url.pathname.slice(BASE.length);
    const body = (call.body ?? {}) as Body;
    const dry = url.searchParams.get("dryRun") === "true";
    if (path === "/changesets" && call.method === "POST") {
      const id = typeof body["id"] === "string" && body["id"].length > 0 ? body["id"] : `0195f3b0-2a2b-7c3d-8e4f-${(0xd100 + ++nextId).toString(16).padStart(12, "0")}`;
      const record: Row = {
        id,
        title: typeof body["title"] === "string" ? body["title"] : "",
        description: typeof body["description"] === "string" && body["description"].length > 0 ? body["description"] : null,
        kind: typeof body["kind"] === "string" ? body["kind"] : "named",
        state: "open",
        owner: author,
        publishAt: null,
        version: 1,
        contentHash: "c0ffee",
        createdAt: now(),
        updatedAt: now(),
        publishedAt: null,
        reviewRequestedAt: null,
        authors: [{ ...author, agent: false, firstAt: now() }],
        entries: [],
      };
      created.set(id, record);
      return { status: 201, body: viewOf(id) };
    }
    const liveOf = (cid: string): Json[] => (moved.get(cid) ?? []).map(({ row, created: isNew }) => ({ entry: row.id, type: row.type, published: [{ locale: row.locale, version: `v-${row.id}`, number: 2 }], unpublished: [], lifecycle: isNew ? "create" : "update", routes: [] }));
    const [, id = "", action = ""] = url.pathname.slice(BASE.length + 1).split("/");
    if (id === "") {
      const state = url.searchParams.get("awaitingMyReview") ? "in_review" : url.searchParams.get("state");
      const kind = url.searchParams.get("kind");
      const owner = url.searchParams.get("owner");
      const all = [...Object.keys(changesetRecords), ...created.keys()].map((cid) => viewOf(cid));
      const items = all
        .filter((c) => {
          const cs = c as Body;
          return (
            (state === null || cs["state"] === state) &&
            (kind === null || cs["kind"] === kind) &&
            (owner !== "me" || (cs["owner"] as Body)["id"] === people.ola.id) &&
            (url.searchParams.get("author") !== "me" || ((cs["authors"] ?? []) as Body[]).some((a) => a["id"] === people.ola.id)) &&
            (url.searchParams.get("finished") !== "false" || (cs["state"] !== "published" && cs["state"] !== "abandoned"))
          );
        })
        .sort((a, b) => String((b as Body)["updatedAt"] ?? "").localeCompare(String((a as Body)["updatedAt"] ?? "")));
      return { status: 200, body: { items: items as Json[], next: null } };
    }
    if (!changesetRecords[id] && !created.has(id)) return undefined;
    const isCreated = created.has(id);
    const base = isCreated ? null : changesetHost(id, decided.get(id)?.options);

    if (action === "" && call.method === "GET") return { status: 200, body: viewOf(id) as Json };
    if (action === "diff") {
      if (isCreated) return { status: 200, body: { changeset: id, contentHash: "c0ffee", state: viewOf(id)["state"] ?? "open", review: viewOf(id)["review"] ?? null, total: movedEntries(id).length, next: null, entries: (moved.get(id) ?? []).map(({ row, created }) => ({ entry: row.id, type: row.type, title: row.title, created, parts: [{ locale: row.locale, changes: [], conflicts: [] }], changes: [] })) } as Json };
      const answer = base ? await base(call) : undefined;
      const diff = bodyOf(answer);
      const view = viewOf(id);
      const entries = ((diff?.["entries"] ?? []) as Body[]).filter((e) => !takenOut.get(id)?.has(String(e["entry"])));
      return diff !== null ? { ...answer!, body: { ...diff, contentHash: view["contentHash"] ?? null, state: view["state"] ?? null, total: entries.length, entries, review: view["review"] ?? null } } : answer;
    }
    if (action === "validate") return { status: 200, body: { valid: true, problem: null, contentHash: "c0ffee", problems: [], problemCount: 0 } };
    if (action === "update" && call.method === "PATCH") {
      const current = overrides.get(id) ?? {};
      const next = { ...current };
      if (typeof body["title"] === "string") next.title = body["title"];
      if (typeof body["description"] === "string") next.description = body["description"];
      else if (body["description"] === null) next.description = null;
      if (!dry) overrides.set(id, next);
      return { status: 200, body: (dry ? { ...viewOf(id), ...(next.title !== undefined ? { title: next.title } : {}), ...(next.description !== undefined ? { description: next.description } : {}) } : viewOf(id)) as Json };
    }
    if (isCreated && action === "entries" && call.method === "POST") {
      const row = shared.find(String(body["entry"] ?? ""));
      if (row === undefined) return undefined;
      if (!dry) {
        moved.set(id, [...(moved.get(id) ?? []).filter((e) => e.row.id !== row.id), { row, created: row.status === "unpublished" }]);
        if (body["move"] === true) shared.moveInto(row.id, id, Array.isArray(body["parts"]) ? (body["parts"] as string[]) : undefined);
      }
      return ok({ ...viewOf(id), warnings: [] } as Json, dry ? "ct_add" : undefined);
    }
    const entry = /\/entries\/([^/]+)\/remove$/.exec(path)?.[1];
    if (!isCreated && entry !== undefined && call.method === "POST") {
      const view = viewOf(id);
      const left = { ...view, entries: (view["entries"] as Body[]).filter((e) => e["id"] !== entry), warnings: [] };
      if (!dry) takenOut.set(id, new Set(takenOut.get(id)).add(entry));
      return ok(left as Json, dry ? "ct_remove" : undefined);
    }
    const next = Object.hasOwn(after, action) && call.method === "POST" ? after[action] : undefined;
    if (next === undefined) {
      if (base !== null) return base(call);
      return undefined;
    }
    if (dry) {
      const token = `ct_${action}`;
      if (base !== null) {
        const genuine = await base(call);
        if (genuine !== undefined) return genuine;
      }
      return ok(isCreated && action === "publish" ? ({ changeset: viewOf(id), entries: liveOf(id), dryRun: true, warnings: [] } as Json) : action === "schedule" ? ({ changeset: viewOf(id), warnings: [] } as Json) : viewOf(id), token);
    }
    const comment = typeof body["comment"] === "string" && body["comment"].length > 0 ? body["comment"] : null;
    const plan = base !== null && action === "publish" ? bodyOf(await base(call)) : null;
    const before = decided.get(id);
    // Publishing or scheduling what was approved keeps its approval.
    const keeps = action === "publish" || action === "schedule";
    decided.set(id, keeps && before ? { ...before, options: { ...before.options, ...next } } : { options: next, comment, at: now() });
    if (!isCreated && (action === "schedule" || action === "unschedule")) {
      const view = viewOf(id);
      rows.set(id, { version: Number(view["version"]) + 1, publishAt: typeof body["publishAt"] === "string" ? body["publishAt"] : null });
    }
    if (isCreated && action === "schedule" && typeof body["publishAt"] === "string") created.get(id)!["publishAt"] = body["publishAt"];
    if (isCreated && action === "unschedule") created.get(id)!["publishAt"] = null;
    if (plan !== null) return { status: 200, body: { ...plan, changeset: viewOf(id) } as Json };
    const view = viewOf(id);
    if (isCreated && action === "publish") for (const { row } of moved.get(id) ?? []) shared.published(row.id);
    if (isCreated && action === "publish") return { status: 200, body: { changeset: view, entries: liveOf(id), dryRun: false, warnings: [] } as Json };
    if (isCreated && action === "request-review") return { status: 200, body: view as Json };
    return ok((action === "schedule" ? { changeset: view, warnings: [] } : view) as Json);
  };
}

/** The news section's page, read for its title where a grant is limited to it (People). */
const newsPage: Json = {
  id: ids.news,
  type: "newsList",
  locale: "en",
  sys: { site: "main", version: null, revision: 1, status: "published", title: "News", url: "https://library.example.com/news", locales: ["en", "nb"], createdAt: ago(9000), updatedAt: ago(9000), publishedAt: ago(9000), firstPublishedAt: ago(9000), parent: ids.home, leases: [] },
  fields: { title: "News" },
};

/** The library's roles, as the People page lists them. */
const libraryRoles: Json[] = [
  { name: "admin", permissions: ["*"], source: "builtIn" },
  { name: "editor", permissions: ["content.read", "content.write", "content.publish"], source: "builtIn" },
  { name: "reviewer", permissions: ["content.read", "changesets.approve"], source: "configuration" },
  { name: "author", permissions: ["content.read", "content.write"], source: "builtIn" },
  { name: "viewer", permissions: ["content.read"], source: "builtIn" },
];

type ListedRow = {
  id: string;
  type: string;
  locale: string | null;
  title: string | null;
  status: "published" | "changed" | "unpublished";
  site: string | null;
  url: string | null;
  locales: string[];
  parent: string | null;
  updatedAt: string;
  /** Who edited it last (Ola when left out). */
  by?: Json;
  deleted?: boolean;
  asset?: Json;
  fields?: { [key: string]: Json };
};

const redirects = (withRedirects({ types: [] }) as { types: Json[] }).types;

const manifestTypes = (): Map<string, { localized: boolean; kind: string; assetKind: string | null; hasRoute: boolean }> => {
  const types = [...((assetManifest as { types?: Json[] }).types ?? []), ...redirects, formTypeDef] as { key: string; kind: string; localized?: boolean; assetKind?: string | null; route?: Json; singleton?: boolean }[];
  return new Map(
    types.map((t) => [t.key, { localized: t.localized === true, kind: t.kind, assetKind: typeof t.assetKind === "string" ? t.assetKind : null, hasRoute: typeof t.route === "object" && t.route !== null }]),
  );
};

const slugOf = (text: string | null): string =>
  (text ?? "untitled")
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, "-")
    .replace(/^-+|-+$/g, "") || "untitled";

const richDoc = (text: string): Json => ({ type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: [{ type: "text", text }] }] });

function fieldsForEntry(row: ListedRow): { [key: string]: Json } {
  const types = manifestTypes();
  const type = types.get(row.type);
  const title = row.title ?? "Untitled";
  const slug = slugOf(title);
  const base: { [key: string]: Json } = (() => {
    if (type?.assetKind !== null && type?.assetKind !== undefined) {
      const blob = row.asset ?? { sha256: "a1".repeat(32), name: `${slug}.jpg`, mediaType: "image/jpeg", size: 81_711, width: 1400, height: 934, focalPoint: null };
      if (type.assetKind === "image") return { alt: title, blob };
      return { title, blob };
    }
    switch (row.type) {
      case "eventPage":
        return {
          slug,
          title,
          summary: "Bring your questions about spring planting: our gardener answers them over coffee.",
          starts: row.id === ids.gardenTalk ? "2027-04-14T16:00:00Z" : "2027-04-21T16:00:00Z",
          place: "The courtyard, by the reading room",
          body: richDoc("Bring your questions and a cutting or two. The talk is free, and there is coffee from half past five."),
          seats: 40,
        };
      case "newsList":
      case "newsStory":
      case "landingPage":
        return { slug, title };
      case "article":
        return { title };
      case "author":
        return { name: title };
      case "tag":
        return { label: title };
      case "menu":
        return { key: title };
      case "siteSettings":
        return { name: "The library" };
      case "redirect":
        return { from: title };
      default:
        return { title };
    }
  })();
  return { ...base, ...(row.fields ?? {}) };
}

function entryViewOf(row: ListedRow, locale: string | null): { [key: string]: Json } {
  const types = manifestTypes();
  const type = types.get(row.type);
  const localized = type?.localized === true;
  const viewLocale = localized ? (locale === "nb" ? "nb" : "en") : null;
  const fields = fieldsForEntry(row);
  const slug = typeof fields["slug"] === "string" ? fields["slug"] : slugOf(row.title);
  const url = type?.hasRoute === true ? `/${slug}` : row.url ?? null;
  const nowAgo = row.updatedAt || ago(120);
  return {
    id: row.id,
    type: row.type,
    locale: viewLocale,
    sys: {
      site: viewLocale === null && type?.assetKind !== null && type?.assetKind !== undefined ? null : row.site ?? "main",
      version: null,
      revision: 4,
      status: row.status,
      title: row.title,
      url,
      locales: row.locales.length > 0 ? row.locales : localized ? ["en", "nb"] : [],
      createdAt: ago(60 * 24 * 30),
      updatedAt: nowAgo,
      publishedAt: row.status === "published" ? ago(60 * 24 * 7) : null,
      firstPublishedAt: row.status === "published" ? ago(60 * 24 * 30) : null,
      parent: row.parent,
      leases: [],
    },
    fields,
  };
}

/** The known library entries (tree nodes, type lists, changesets and assets), each openable in the editor. */
function libraryDirectory(): Map<string, ListedRow> {
  const directory = new Map<string, ListedRow>();
  const add = (row: { [key: string]: Json }): void => {
    const id = typeof row["id"] === "string" ? row["id"] : null;
    const type = typeof row["type"] === "string" ? row["type"] : null;
    if (id === null || type === null) return;
    const statusRaw = row["status"];
    const status: ListedRow["status"] = statusRaw === "changed" || statusRaw === "unpublished" ? statusRaw : "published";
    const locales = Array.isArray(row["locales"]) ? (row["locales"] as Json[]).filter((l): l is string => typeof l === "string") : [];
    const entry: ListedRow = {
      id,
      type,
      locale: typeof row["locale"] === "string" ? row["locale"] : null,
      title: typeof row["title"] === "string" ? row["title"] : null,
      status,
      site: typeof row["site"] === "string" ? row["site"] : null,
      url: typeof row["url"] === "string" ? row["url"] : null,
      locales,
      parent: typeof row["parent"] === "string" ? row["parent"] : null,
      updatedAt: typeof row["updatedAt"] === "string" ? row["updatedAt"] : ago(120),
      deleted: row["deleted"] === true,
      ...(row["lastEdit"] !== undefined && row["lastEdit"] !== null ? { by: (row["lastEdit"] as Body)["by"] ?? null } : {}),
      ...(row["asset"] !== undefined && row["asset"] !== null ? { asset: row["asset"] } : {}),
    };
    if (!directory.has(id)) directory.set(id, entry);
  };
  const nodeIds = (root: string | null, layer: string | null): void => {
    for (const node of treeLevel(root, layer) as unknown as { [key: string]: Json }[]) add(node);
  };
  for (const [root, layer] of [
    [null, null],
    [ids.home, null],
    [ids.news, null],
    [ids.home, changesets.april],
    [ids.news, changesets.april],
  ] as [string | null, string | null][]) {
    nodeIds(root, layer);
  }
  for (const row of assetRows() as unknown as { [key: string]: Json }[]) add(row);
  for (const [type, def] of manifestTypes()) {
    // The redirects are the redirect store's (libraryWorld).
    if (def.assetKind !== null || type === "redirect") continue;
    for (const row of typeList(type) as unknown as { [key: string]: Json }[]) add(row);
  }
  for (const id of Object.keys(changesetRecords)) {
    const entries = (changesetView(id)["entries"] as { [key: string]: Json }[] | undefined) ?? [];
    for (const entry of entries) {
      add({ ...entry, status: entry["id"] === ids.springHours ? "unpublished" : "published", locale: "en", locales: ["en"], parent: ids.home, updatedAt: ago(60) });
    }
  }
  // The recently edited rows and the search's extra hits.
  add({ id: "0195f3b0-0000-7000-8000-0000000000a1", type: "article", title: "Five books for a rainy weekend", status: "published", locale: "en", locales: ["en", "nb"], parent: null, updatedAt: ago(60 * 26) });
  add({ id: "0195f3b0-0000-7000-8000-0000000000a2", type: "author", title: "Ingrid Berg", status: "published", locale: null, locales: [], parent: null, updatedAt: ago(60 * 49) });
  add({ id: "0195f3b0-0000-7000-8000-0000000000a3", type: "article", title: "Gardening books for spring", status: "published", locale: "en", locales: ["en", "nb"], parent: null, updatedAt: ago(60 * 2) });
  return directory;
}

/** Reads the known entries' forms, leases, history and references (edits and publishing are wrapped around it). */
function directoryHost(directory: Map<string, ListedRow>): Handler {
  return (call: Call): Answer | undefined => {
    const url = new URL(call.path, "https://library.example.com");
    const path = url.pathname.slice(BASE.length);
    const segments = path.split("/").filter((s) => s.length > 0);
    if (segments[0] !== "entries") return undefined;
    const id = decodeURIComponent(segments[1] ?? "");
    const row = directory.get(id);
    if (!row) return undefined;
    const rest = segments.slice(2).join("/");
    const reads = call.method === "GET";
    const body = (call.body ?? {}) as { [key: string]: Json };
    const layer = (reads ? url.searchParams.get("changeset") : typeof body["changeset"] === "string" ? body["changeset"] : null) ?? null;
    const localeParam = reads ? url.searchParams.get("locale") : typeof body["locale"] === "string" ? body["locale"] : null;
    const view = entryViewOf(row, localeParam);
    const locale = view["locale"] ?? null;
    if (rest === "" && reads) return { status: 200, body: view as Json };
    if (rest === "leases") return { status: 200, body: leaseAnswer(id, call, [], { locale: typeof locale === "string" ? locale : null, changeset: layer }) };
    if (rest === "leases/release") return { status: 200, body: leaseAnswer(id, call) };
    if (rest === "events") return { status: 200, body: { items: [], next: null } };
    if (rest === "drafts") return { status: 200, body: { entry: id, items: [], changes: [] } };
    if (rest === "references") return { status: 200, body: { items: [], next: null } };
    if (rest === "versions" && reads) {
      return {
        status: 200,
        body: {
          items: [
            {
              id: `v-${id}`,
              number: 7,
              locale,
              kind: "published",
              reason: null,
              note: null,
              changeset: null,
              actor: { kind: "user", id: people.ola.id, client: null },
              createdAt: row.updatedAt,
              parents: [],
              current: true,
            },
          ],
          next: null,
        },
      };
    }
    if (rest === "diff") {
      const from = url.searchParams.get("from") ?? "published";
      const to = url.searchParams.get("to") ?? "draft";
      return { status: 200, body: { entry: id, type: row.type, from, to, parts: [{ locale, before: true, after: true, changes: [] }] } };
    }
    if (rest === "checkpoints" && call.method === "POST") {
      return {
        status: 201,
        body: {
          entry: id,
          target: { kind: layer === null ? "shared" : "changeset" },
          versions: [{ id: `v-${id}`, number: 8, locale, kind: "checkpoint", reason: "manual", note: typeof body["note"] === "string" ? body["note"] : null, changeset: layer, actor: { kind: "user", id: people.ola.id, client: null }, createdAt: ago(0), parents: [], current: false }],
        },
      };
    }
    if (rest === "publish") return undefined;
    return undefined;
  };
}

/**
 * One host over every fixture: each call goes to the host that owns its path; access is all of theirs. The scenes'
 * own actions work (saving, publishing, moving, creating, inviting, webhooks, jobs, handlers, events, deciding a changeset) and
 * are gone on the next load: every section answers from memory, as a real admin would.
 */
export function libraryWorld(options: { forms?: FormsOptions } = {}): Handler {
  const tree = libraryHost();
  const editor = editorHost();
  const assets = assetHost();
  const settingsState: SettingsState = { language: null };
  const peopleState = createPeopleHost({ site: "main", origin: "https://library.example.com", rows: peopleRows(), roles: libraryRoles });
  const passkeys = ((passkeyList(2) as { items?: Json }).items ?? []) as Json[];
  const connections = ((connectionList() as { items?: Json }).items ?? []) as Json[];
  const settingsStateHost = createSettingsHost({ actorId: people.ola.id, passkeys, connections, state: settingsState });
  const system = createSystemHost({
    actor: { kind: "user", id: people.ola.id, client: null },
    fields: ["title", "summary", "slug", "place", "starts", "seats", "body", "image", "speaker", "signUp", "alt"],
  });
  const statistics = createDemoStatistics("library");
  const forms = createDemoForms(options.forms);
  const review = changesetHost(changesets.newsletter);
  const assetIdSet = new Set<string>(Object.values(assetIds));
  const directory = libraryDirectory();
  const redirectStore = createRedirectStore({ titleOf: (id) => directory.get(id)?.title ?? null });
  for (const row of redirectStore.rows())
    directory.set(row.id, { id: row.id, type: "redirect", locale: null, title: row.title, status: row.status, site: "main", url: null, locales: [], parent: null, updatedAt: row.updatedAt, deleted: row.deleted, fields: row.fields });
  for (const row of demoFormEntries)
    directory.set(row.id, {
      id: row.id, type: "form", locale: "en", title: row.title, status: row.deleted ? "unpublished" : "published", site: "main", url: null,
      locales: ["en", "nb"], parent: null, updatedAt: ago(60 * 24), deleted: row.deleted,
      fields: { title: row.title, submitText: "Send", successMessage: row.successMessage },
    });
  const directoryBase = directoryHost(directory);
  const editableById = new Map<string, Editable>();
  /** Whose shared draft went into a changeset: not among the shared draft's edits any more. */
  const inChangeset = new Set<string>();
  const settle = (id: string, status: ListedRow["status"]) => {
    const row = directory.get(id);
    if (row === undefined) return;
    row.status = status;
    row.updatedAt = new Date().toISOString();
    row.by = people.ola;
    inChangeset.delete(id);
  };
  const follow = (id: string) => (what: "saved" | "published") => {
    if (what === "published") settle(id, "published");
    else settle(id, directory.get(id)?.status === "unpublished" ? "unpublished" : "changed");
  };
  const blossom = editable(assets, assetIds.blossom, follow(assetIds.blossom));
  const gardenTalk = editable(editor, ids.gardenTalk, follow(ids.gardenTalk));
  const decisions = changesetPages({
    find: (id) => directory.get(id),
    moveInto: (id, changeset, parts) => {
      const host = id === assetIds.blossom ? blossom : id === ids.gardenTalk ? gardenTalk : editableEntry(id);
      host.moveInto(changeset, parts);
      inChangeset.add(id);
    },
    published: (id) => settle(id, "published"),
  });
  /** The shared draft's edits (entries.find by status, over every type), newest first. */
  const editsOf = (status: string, mine: boolean): Json[] =>
    [...directory.values()]
      .filter((row) => !row.deleted && !inChangeset.has(row.id) && (status === "draft" ? row.status === "unpublished" : row.status === status))
      .map((row): Body => ({
        id: row.id,
        type: row.type,
        locale: row.locale,
        title: row.title,
        status: row.status,
        site: row.site,
        url: row.url,
        locales: row.locales,
        parent: row.parent,
        updatedAt: row.updatedAt,
        lastEdit: { at: row.updatedAt, by: row.by ?? people.ola },
        leases: [],
        hasDraftChanges: true,
      }))
      .filter((row) => !mine || ((row["lastEdit"] as Body)["by"] as Body)["id"] === people.ola.id)
      .sort((a, b) => String(b["updatedAt"]).localeCompare(String(a["updatedAt"])));
  const uploads = new Map<string, Row>();
  const createdIds = new Set<string>();
  const treeRows = new Map<string, Row>();
  const nodeParent = new Map<string, string | null>();
  const childOrder = new Map<string, string[]>();
  const addTreeNode = (raw: { [key: string]: Json }): void => {
    const nodeId = typeof raw["id"] === "string" ? raw["id"] : null;
    if (nodeId === null) return;
    treeRows.set(nodeId, JSON.parse(JSON.stringify(raw)) as Row);
    const parent = typeof raw["parent"] === "string" ? raw["parent"] : null;
    nodeParent.set(nodeId, parent);
    const key = parent ?? "";
    const list = childOrder.get(key) ?? [];
    if (!list.includes(nodeId)) list.push(nodeId);
    childOrder.set(key, list);
  };
  for (const node of treeLevel(null, null) as unknown as Row[]) addTreeNode(node);
  for (const node of treeLevel(ids.home, null) as unknown as Row[]) addTreeNode(node);
  for (const node of treeLevel(ids.news, null) as unknown as Row[]) addTreeNode(node);
  let newEntries = 0;
  let uploadsSeq = 0;
  const hashOf = (text: string): string => {
    let out = "";
    for (let i = 0; i < 4; i++) {
      let h = 2166136261;
      for (let j = 0; j < text.length; j++) h = Math.imul(h ^ text.charCodeAt(j) ^ (i * 31), 16777619);
      out += (h >>> 0).toString(16).padStart(8, "0");
    }
    return out;
  };
  const newId = (): string => `0195f3b0-0000-7000-8000-${(0xe100 + ++newEntries).toString(16).padStart(12, "0")}`;
  const createEntry = (call: Call): Answer => {
    const url = new URL(call.path, "https://library.example.com");
    const body = (call.body ?? {}) as Body;
    const type = typeof body["type"] === "string" ? body["type"] : "";
    const def = manifestTypes().get(type);
    const fields = (body["fields"] ?? {}) as Body;
    if (def?.assetKind !== null && def?.assetKind !== undefined) {
      const rawBlob = (fields["blob"] ?? {}) as Body;
      const sha = typeof rawBlob["sha256"] === "string" ? rawBlob["sha256"] : hashOf(`${type}|${Date.now()}`);
      const info = uploads.get(sha);
      const name = typeof rawBlob["name"] === "string" ? rawBlob["name"] : (typeof info?.["name"] === "string" ? info["name"] : "upload.jpg");
      const mediaType = typeof info?.["mediaType"] === "string" ? info["mediaType"] : def.assetKind === "image" ? "image/jpeg" : "application/pdf";
      const blob: Row = {
        sha256: sha,
        name,
        mediaType,
        size: typeof info?.["size"] === "number" ? info["size"] : 184_320,
        width: typeof info?.["width"] === "number" ? info["width"] : mediaType.startsWith("image/") ? 1600 : null,
        height: typeof info?.["height"] === "number" ? info["height"] : mediaType.startsWith("image/") ? 1067 : null,
        focalPoint: null,
      };
      const title = type === "image" ? (typeof fields["alt"] === "string" && fields["alt"].length > 0 ? fields["alt"] : name) : typeof fields["title"] === "string" && fields["title"].length > 0 ? fields["title"] : name;
      const id = newId();
      const row: ListedRow = { id, type, locale: null, title, status: "unpublished", site: null, url: null, locales: [], parent: null, updatedAt: new Date().toISOString(), asset: blob };
      directory.set(id, row);
      createdIds.add(id);
      return {
        status: 201,
        body: {
          entry: entryViewOf(row, null) as Json,
          target: { kind: body["changeset"] ? "changeset" : "shared" },
          draft: { revision: 1, changedFields: ["blob"], conflicts: [] },
          changes: [],
          sideEffects: [],
          warnings: [],
        },
      };
    }
    if (def !== undefined) {
      const id = newId();
      const title = typeof fields["title"] === "string" && fields["title"].length > 0 ? fields["title"] : typeof fields["name"] === "string" && fields["name"].length > 0 ? fields["name"] : typeof fields["from"] === "string" ? fields["from"] : "Untitled";
      const localized = def.localized;
      const locale = localized ? (typeof body["locale"] === "string" && body["locale"].length > 0 ? body["locale"] : "en") : null;
      const parent = typeof body["parent"] === "string" && body["parent"].length > 0 ? body["parent"] : null;
      const storedFields: Row = { ...fields, ...(typeof fields["title"] !== "string" && typeof fields["name"] !== "string" ? { title } : {}), ...(typeof fields["name"] === "string" ? { name: fields["name"] } : {}) };
      const row: ListedRow = {
        id,
        type,
        locale,
        title,
        status: "unpublished",
        site: def.kind === "asset" ? null : "main",
        url: null,
        locales: localized ? ["en", "nb"] : [],
        parent,
        updatedAt: new Date().toISOString(),
        fields: storedFields,
      };
      directory.set(id, row);
      createdIds.add(id);
      if (def.kind === "page") {
        addTreeNode({
          id,
          type,
          locale: locale ?? "en",
          title,
          status: "unpublished",
          statuses: [{ locale: locale ?? "en", status: "unpublished" }],
          locales: localized ? ["en", "nb"] : [],
          parent,
          url: null,
          updatedAt: row.updatedAt,
          depth: parent === null ? 0 : 1,
          hasChildren: false,
          moved: false,
          leases: [],
        });
      }
      return {
        status: 201,
        body: {
          entry: entryViewOf(row, locale) as Json,
          target: { kind: body["changeset"] ? "changeset" : "shared" },
          draft: { revision: 1, changedFields: Object.keys(fields), conflicts: [] },
          changes: [],
          sideEffects: [],
          warnings: [],
        },
      };
    }
    return {
      status: 400,
      body: { type: "about:blank", title: "Refused", status: 400, code: "refused", reason: "notInDemo", detail: "New entries of this type aren't part of this demonstration.", hint: "This is demonstration content." },
    };
  };
  const moveEntry = (call: Call): Answer => {
    const url = new URL(call.path, "https://library.example.com");
    const path = url.pathname.slice(BASE.length);
    const parts = path.split("/").filter((s) => s.length > 0);
    const entryId = decodeURIComponent(parts[1] ?? "");
    const row = directory.get(entryId);
    if (!row) return { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "entryNotFound", detail: "No entry has that id.", hint: "Reload the tree." } };
    const body = (call.body ?? {}) as Body;
    const dry = url.searchParams.get("dryRun") === "true";
    const beforeId = typeof body["before"] === "string" ? body["before"] : null;
    const afterId = typeof body["after"] === "string" ? body["after"] : null;
    let newParent: string | null = null;
    if (body["root"] === true) newParent = null;
    else if (typeof body["parent"] === "string" && body["parent"].length > 0) newParent = body["parent"];
    else if (beforeId !== null) newParent = nodeParent.get(beforeId) ?? null;
    else if (afterId !== null) newParent = nodeParent.get(afterId) ?? null;
    const currentParent = nodeParent.get(entryId) ?? row.parent;
    const result = {
      entry: entryViewOf(row, row.locale) as Json,
      target: { kind: body["changeset"] ? "changeset" : "shared" },
      draft: { revision: 1, changedFields: ["parent"], conflicts: [] },
      changes: [],
      warnings: [],
      moved: { routes: [], total: 0 },
    };
    if (dry) return { status: 200, headers: { "aronia-confirm-token": "ct_move" }, body: result as Json };
    if (treeRows.has(entryId)) {
      const oldKey = currentParent ?? "";
      childOrder.set(oldKey, (childOrder.get(oldKey) ?? []).filter((x) => x !== entryId));
      const newKey = newParent ?? "";
      const siblings = childOrder.get(newKey) ?? [];
      if (beforeId !== null && siblings.includes(beforeId)) siblings.splice(siblings.indexOf(beforeId), 0, entryId);
      else if (afterId !== null && siblings.includes(afterId)) siblings.splice(siblings.indexOf(afterId) + 1, 0, entryId);
      else if (!siblings.includes(entryId)) siblings.push(entryId);
      childOrder.set(newKey, siblings);
      nodeParent.set(entryId, newParent);
      const raw = treeRows.get(entryId)!;
      raw["parent"] = newParent;
      raw["moved"] = newParent !== currentParent;
      raw["updatedAt"] = new Date().toISOString();
      row.parent = newParent;
    }
    return { status: 200, body: result as Json };
  };
  const entryAction = (call: Call, entryId: string, action: string): Answer => {
    const url = new URL(call.path, "https://library.example.com");
    const dry = url.searchParams.get("dryRun") === "true";
    const row = directory.get(entryId);
    if (!row) return { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "entryNotFound", detail: "No entry has that id.", hint: "Reload the list." } };
    const response = (target: ListedRow): Answer => ({
      status: 200,
      ...(dry ? { headers: { "aronia-confirm-token": `ct_${action}` } } : {}),
      body: {
        entry: entryViewOf(target, target.locale) as Json,
        target: { kind: "shared" },
        draft: null,
        changes: [],
        sideEffects: [],
        warnings: [],
      },
    });
    if (dry) {
      if (action === "duplicate") {
        const copyRow: ListedRow = { ...row, id: newId(), title: `${row.title ?? "Untitled"} (copy)`, status: "unpublished" };
        // A dry run of a duplicate shows what it would make without keeping it.
        return response(copyRow);
      }
      return response(row);
    }
    if (action === "unpublish") {
      row.status = "unpublished";
      const raw = treeRows.get(entryId);
      if (raw) {
        raw["status"] = "unpublished";
        raw["statuses"] = [{ locale: row.locale ?? "en", status: "unpublished" }];
        raw["updatedAt"] = new Date().toISOString();
      }
      return response(row);
    }
    if (action === "delete") {
      row.deleted = true;
      row.status = "unpublished";
      if (treeRows.has(entryId)) {
        const parent = nodeParent.get(entryId) ?? "";
        childOrder.set(parent, (childOrder.get(parent) ?? []).filter((x) => x !== entryId));
        treeRows.delete(entryId);
      }
      return response(row);
    }
    if (action === "restore") {
      row.deleted = false;
      return response(row);
    }
    if (action === "duplicate") {
      const id = newId();
      const copyRow: ListedRow = { ...row, id, title: `${row.title ?? "Untitled"} (copy)`, status: "unpublished", updatedAt: new Date().toISOString() };
      directory.set(id, copyRow);
      createdIds.add(id);
      if (treeRows.has(entryId)) {
        const raw = JSON.parse(JSON.stringify(treeRows.get(entryId))) as Row;
        raw["id"] = id;
        raw["title"] = copyRow.title;
        raw["status"] = "unpublished";
        addTreeNode(raw);
      }
      return response(copyRow);
    }
    return { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "unknownAction", detail: "There is no such action.", hint: "Reload the page." } };
  };
  const treeAnswer = (call: Call): Answer => {
    const url = new URL(call.path, "https://library.example.com");
    const root = url.searchParams.get("root");
    const layer = url.searchParams.get("changeset");
    const nodeJson = (nodeId: string, depth: number): Row => {
      const raw = JSON.parse(JSON.stringify(treeRows.get(nodeId) ?? { id: nodeId, type: "landingPage", title: "", status: "published", locales: ["en"] })) as Row;
      const kids = childOrder.get(nodeId) ?? [];
      return { ...raw, parent: nodeParent.get(nodeId) ?? null, depth, hasChildren: kids.length > 0 };
    };
    if (root === null) {
      const top = (childOrder.get("") ?? []).map((nodeId) => nodeJson(nodeId, 0));
      return { status: 200, body: { site: "main", changeset: layer, items: top as Json[], next: null } };
    }
    if (!treeRows.has(root)) return notInTree;
    // One page by itself: how the panel finds where the page on the stage is.
    if (url.searchParams.get("depth") === "0") return { status: 200, body: { site: "main", changeset: layer, items: [nodeJson(root, 0)] as Json[], next: null } };
    const children = (childOrder.get(root) ?? []).map((nodeId) => nodeJson(nodeId, 1));
    return { status: 200, body: { site: "main", changeset: layer, items: [nodeJson(root, 0), ...children] as Json[], next: null } };
  };
  const editableEntry = (id: string): Editable => {
    let host = editableById.get(id);
    if (!host) {
      host = editable(directoryBase, id, follow(id));
      editableById.set(id, host);
    }
    return host;
  };

  const ops = new Set<string>();
  const permissions = new Set<string>();
  const ask: Call = { method: "GET", path: `${BASE}/access`, body: null, authorization: null, idempotencyKey: null, file: null, confirmToken: null };
  for (const host of [tree, editor, assets, peopleHost(), systemHost(), review]) {
    const answer = host(ask) as { body: { operations: string[]; permissions: string[] } } | undefined;
    answer?.body?.operations?.forEach((o) => ops.add(o));
    answer?.body?.permissions?.forEach((p) => permissions.add(p));
  }
  for (const op of ["passkeys.list", "passkeys.delete", "passkeys.beginRegistration", "passkeys.register", "connections.list", "connections.revoke", "users.setPreferences", "redirects.list", "redirects.check", ...statisticsOperations, ...formsOperations]) ops.add(op);
  permissions.add("roles.manage");

  return withOthers(async (call: Call): Promise<Answer> => {
    const url = new URL(call.path, "https://library.example.com");
    const path = url.pathname.slice(BASE.length);
    const id = path.split("/")[2] ?? "";
    if (path === "/access")
      return {
        status: 200,
        body: accessOf({
          operations: [...ops],
          permissions: [...permissions],
          preferences: { language: settingsState.language },
          approve: true,
        }) as Json,
      };
    if (path === "/schema") {
      const answer = await assets(call);
      const body = bodyOf(answer);
      return body === null ? answer : ok({ ...body, manifest: withFormType(withRedirects(body["manifest"] ?? null)) });
    }
    if (path === "/uploads" && call.method === "POST") {
      const name = call.file ?? "upload.jpg";
      const lower = name.toLowerCase();
      const mediaType = lower.endsWith(".pdf") ? "application/pdf" : lower.endsWith(".png") ? "image/png" : lower.endsWith(".webp") ? "image/webp" : lower.endsWith(".svg") ? "image/svg+xml" : lower.endsWith(".webm") ? "video/webm" : lower.endsWith(".wav") ? "audio/wav" : lower.endsWith(".mp4") ? "video/mp4" : lower.endsWith(".mp3") ? "audio/mpeg" : lower.endsWith(".avi") ? "video/x-msvideo" : "image/jpeg";
      const sha = hashOf(`${name}|${++uploadsSeq}|${Date.now()}`);
      const blob: Row = { sha256: sha, name, mediaType, size: 184_320, width: mediaType.startsWith("image/") ? 1400 : null, height: mediaType.startsWith("image/") ? 934 : null, duration: null, createdAt: new Date().toISOString() };
      uploads.set(sha, blob);
      return { status: 201, body: { blob, created: true } };
    }
    const uploadFile = /^\/uploads\/([^/]+)\/file$/.exec(path);
    if (uploadFile && call.method === "GET") {
      const sha = decodeURIComponent(uploadFile[1] ?? "");
      const photo = demoPhotos[sha];
      if (photo !== undefined) return { status: 200, file: photo };
      const info = uploads.get(sha);
      if (info === undefined) return assets(call);
      if (info["mediaType"] === "application/pdf") return { status: 200, body: "<html><body>Demonstration file</body></html>" as Json, headers: { "content-type": "text/html" } };
      return { status: 200, file: photos.lake };
    }
    const uploadLink = /^\/uploads\/([^/]+)\/link$/.exec(path);
    if (uploadLink && call.method === "GET") {
      const sha = decodeURIComponent(uploadLink[1] ?? "");
      const mediaType = sha === "a6".repeat(32) ? "video/webm" : sha === "a7".repeat(32) ? "audio/wav" : sha === "a8".repeat(32) ? "video/x-msvideo" : (uploads.get(sha)?.["mediaType"] as string | undefined) ?? null;
      const playable = mediaType === null ? null : fixturePlayableType(mediaType);
      const media = playable === null ? null : fixtureMediaDataUrl(playable);
      return { status: 200, body: { url: media ?? `${BASE}/uploads/${sha}/content?access=4102444800~demo`, expiresAt: "2100-01-01T00:00:00Z" } };
    }
    const uploadContent = /^\/uploads\/([^/]+)\/content$/.exec(path);
    if (uploadContent && call.method === "GET") {
      const sha = decodeURIComponent(uploadContent[1] ?? "");
      const info = uploads.get(sha);
      const mediaType = info?.["mediaType"] as string | undefined;
      if (sha === "a8".repeat(32) || mediaType === "video/x-msvideo") return mediaAnswer(fixtureAvi(), "video/x-msvideo", call.range, (info?.["name"] as string | undefined) ?? "archive-clip.avi");
      if (sha === "a6".repeat(32) || mediaType?.startsWith("video/") === true) return mediaAnswer(fixtureWebm(), "video/webm", call.range, (info?.["name"] as string | undefined) ?? "reading-room-tour.webm");
      if (sha === "a7".repeat(32) || mediaType?.startsWith("audio/") === true) return mediaAnswer(fixtureWav(), "audio/wav", call.range, (info?.["name"] as string | undefined) ?? "interview.wav");
      return { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "blob" } };
    }
    const uploadGet = /^\/uploads\/([^/]+)$/.exec(path);
    if (uploadGet && call.method === "GET") {
      const info = uploads.get(decodeURIComponent(uploadGet[1] ?? ""));
      if (info !== undefined) return { status: 200, body: info };
      return assets(call);
    }
    if (path === "/users/me/preferences") return settingsStateHost(call);
    if (path.startsWith("/users") || path.startsWith("/roles")) return peopleState(call);
    if (path.startsWith("/passkeys") || path.startsWith("/connections")) return settingsStateHost(call);
    if (path.startsWith("/statistics/")) return statistics(call);
    if (path === "/forms" || path.startsWith("/forms/")) return forms(call);
    if (/^\/(webhooks|jobs|handlers|events)(\/|$)/.test(path)) return system(call);
    if (path.startsWith("/redirects")) return redirectStore.handler(call);
    if (path === "/entries" && call.method === "POST") {
      const made = createEntry(call);
      const entry = made?.status === 201 && "body" in made ? ((made.body as Body)["entry"] as Body) : null;
      if (entry?.["type"] === "redirect") redirectStore.put(String(entry["id"]), ((call.body as Body)["fields"] ?? {}) as Body);
      return made;
    }
    if (path.startsWith("/entries/") && directory.get(id)?.type === "redirect" && call.method !== "GET" && url.searchParams.get("dryRun") !== "true") {
      const action = path.split("/")[3];
      const answer = action === "delete" || action === "restore" ? entryAction(call, id, action) : await editableEntry(id)(call);
      if (action === "publish" || action === "delete" || action === "restore") redirectStore.note(id, action);
      else if (call.method === "PATCH") {
        const entry = bodyOf(answer)?.["entry"] as Body | undefined;
        if (entry) redirectStore.put(id, entry["fields"] as Body);
      }
      return answer;
    }
    if (path === `/sites/${"main"}/tree` && call.method === "GET") return treeAnswer(call);
    if (path.startsWith("/entries/") && path.endsWith("/move") && call.method === "POST") return moveEntry(call);
    const entryActionMatch = /^\/entries\/([^/]+)\/(unpublish|delete|duplicate|restore)$/.exec(path);
    if (entryActionMatch && call.method === "POST") return entryAction(call, decodeURIComponent(entryActionMatch[1] ?? ""), entryActionMatch[2] ?? "");
    if (path === `/entries/${ids.news}` && call.method === "GET") return { status: 200, body: newsPage };
    if (path.startsWith("/entries/") && id === assetIds.blossom) return blossom(call);
    if (path.startsWith("/entries/") && assetIdSet.has(id)) return editableEntry(id)(call);
    if (path.startsWith("/entries/") && id === ids.gardenTalk) return gardenTalk(call);
    if (path.startsWith("/entries/") && directory.has(id)) return editableEntry(id)(call);
    if (path === "/entries" && call.method === "GET" && url.searchParams.getAll("type").some((t) => {
      const kind = manifestTypes().get(t)?.assetKind;
      return kind !== null && kind !== undefined;
    })) {
      if (url.searchParams.get("deleted") === "true") return assets(call);
      const types = url.searchParams.getAll("type");
      const q = (url.searchParams.get("q") ?? "").toLowerCase();
      const status = url.searchParams.get("status");
      const mediaType = url.searchParams.get("mediaType");
      const prefix = mediaType !== null && mediaType.endsWith("/*") ? mediaType.slice(0, -1) : mediaType;
      const assetType = (row: ListedRow) => {
        const kind = manifestTypes().get(row.type)?.assetKind;
        return kind !== null && kind !== undefined;
      };
      const items = [...directory.values()]
        .filter((row) => assetType(row) && (types.length === 0 || types.includes(row.type)))
        .filter((row) => hasWords(row.title, q))
        .filter((row) => {
          if (status === null) return true;
          if (status === "draft") return row.status === "unpublished";
          return row.status === status;
        })
        .filter((row) => prefix === null || typeof (row.asset as Body | undefined)?.["mediaType"] === "string" && String((row.asset as Body)["mediaType"]).startsWith(prefix))
        .map((row) => ({
          id: row.id,
          type: row.type,
          locale: null,
          title: row.title,
          status: row.status,
          site: null,
          url: null,
          locales: [],
          parent: null,
          updatedAt: row.updatedAt,
          lastEdit: { at: row.updatedAt, by: people.ola },
          ...(row.asset !== undefined ? { asset: row.asset } : {}),
        }));
      return { status: 200, body: { items: items as Json[], next: null } };
    }
    const status = url.searchParams.get("status");
    if (path === "/entries" && call.method === "GET" && (status === "draft" || status === "changed") && url.searchParams.getAll("type").length === 0 && !url.searchParams.get("changeset"))
      return { status: 200, body: { items: editsOf(status, url.searchParams.get("editedBy") === "me"), next: null } };
    if (path === "/entries" && call.method === "GET") {
      const base = (await tree(call)) ?? { status: 200, body: { items: [], next: null } };
      const list = bodyOf(base) as Body | null;
      if (list === null || createdIds.size === 0) return base;
      const types = url.searchParams.getAll("type");
      const q = (url.searchParams.get("q") ?? "").toLowerCase();
      const created = [...createdIds]
        .map((cid) => directory.get(cid))
        .filter((row): row is ListedRow => {
          if (row === undefined) return false;
          const kind = manifestTypes().get(row.type)?.assetKind;
          return kind === null || kind === undefined;
        })
        .filter((row) => types.length === 0 || types.includes(row.type))
        .filter((row) => hasWords(row.title, q))
        .map((row) => ({
          id: row.id,
          type: row.type,
          locale: row.locale ?? "en",
          title: row.title,
          status: row.status,
          site: "main",
          url: null,
          locales: row.locales,
          parent: row.parent,
          updatedAt: row.updatedAt,
          statuses: row.locales.map((locale) => ({ locale, status: row.status })),
          lastEdit: { at: row.updatedAt, by: people.ola },
          leases: [],
        }));
      if (created.length === 0) return base;
      return { ...base, body: { ...list, items: [...((list["items"] as Json[] | undefined) ?? []), ...(created as Json[])] } as Json };
    }
    if (path.startsWith("/changesets")) return decisions(call);
    return tree(call);
  });
}

/**
 * The library with the assistant on for Ola (docs: the assistant's panel and a turn that made a changeset).
 * The library world answers everything else; this adds the assistant's state and one scripted turn, and grants
 * `assistant.use`, so the panel opens and a sent message comes back as a finished turn with a changeset card.
 */
export function assistantWorld(): Handler {
  const library = libraryWorld();
  return async (call: Call) => {
    const url = new URL(call.path, "https://library.example.com");
    const path = url.pathname.slice(BASE.length);
    if (path === "/assistant" && call.method === "GET") {
      return {
        status: 200,
        body: { on: true, off: null, models: ["default"], defaultModel: "default", budget: { day: "2026-11-29", daily: 100_000, used: 28_000, remaining: 72_000 } },
      };
    }
    if (path === "/assistant/turns" && call.method === "POST") {
      return { status: 200, events: scriptTurn([], shortenTurn).events };
    }
    if (path === `/changesets/${assistantChangeset}` && call.method === "GET") {
      return { status: 200, body: assistantChangesetView() };
    }
    const answer = await library(call);
    if (path === "/access" && answer !== undefined && "body" in answer && typeof answer.body === "object" && answer.body !== null && !Array.isArray(answer.body)) {
      const body = answer.body as { [key: string]: Json };
      const permissions = Array.isArray(body["permissions"]) ? (body["permissions"] as Json[]) : [];
      const next = permissions.includes("assistant.use") ? permissions : [...permissions, "assistant.use"];
      return { ...answer, body: { ...body, permissions: next } };
    }
    return answer;
  };
}
