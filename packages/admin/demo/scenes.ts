// The demonstration opened at one part of the admin, for the website's docs: `index.html?scene=media` and so on. A scene
// is a world and a path. The journal is the start page's demonstration (demo/host.ts, with its working preview); the
// library is the stories' content (testing/fixtures.ts), which covers every section, and has no preview pane. Opened
// with a scene the demonstration hides its switch. scripts/admin-demo-shots.mjs captures the docs' screenshots from these.
import type { JsonValue } from "@aronia-cms/client";
import { canonical, type JsonObject } from "../src/model/diff.js";
import { applyAsPatch, type Change, type ListOp } from "../src/model/patch.js";
import type { Answer, Call, Handler, Json } from "../testing/fakeHost.js";
import { accessOf } from "../testing/fakeHost.js";
import { ago, assetHost, assetIds, changesetHost, changesetRecords, changesets, changesetView, editorHost, ids, libraryHost, peopleHost, systemHost, type ChangesetOptions } from "../testing/fixtures.js";
import { editorPath } from "./DemoSwitch.js";

const BASE = "/api/authoring/v1";

export type World = "journal" | "library";
export interface Scene {
  world: World;
  /** The admin path it opens at, after /admin. */
  path: string;
}

const library = (path: string): Scene => ({ world: "library", path });

export const scenes = {
  home: library("/"),
  tree: library("/content"),
  editor: { world: "journal", path: editorPath },
  changesets: library("/changesets"),
  review: library(`/changesets/${changesets.newsletter}`),
  media: library("/assets"),
  "media-list": library("/assets?view=list"),
  asset: library(`/entries/${assetIds.blossom}`),
  people: library("/people"),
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

const bodyOf = (answer: Answer): Body | null => (answer?.status === 200 && answer.body !== null && typeof answer.body === "object" && !Array.isArray(answer.body) ? answer.body : null);
const ok = (body: Json, token?: string): Answer => ({ status: 200, body, ...(token === undefined ? {} : { headers: { "aronia-confirm-token": token } }) });
const changesBetween = (before: Body, after: Body): Body[] =>
  [...new Set([...Object.keys(before), ...Object.keys(after)])]
    .filter((key) => canonical((before[key] ?? null) as JsonValue) !== canonical((after[key] ?? null) as JsonValue))
    .map((path) => ({ path, before: before[path] ?? null, after: after[path] ?? null }));

/** A fixture entry's host, with what the visitor changes and publishes kept in memory (the fixtures answer reads only). */
function editable(host: Handler, id: string): (call: Call) => Answer | Promise<Answer> {
  const parts = new Map<string, { fields: Body; published: Body; revision: number; at: string; status: string }>();
  return async (call) => {
    const url = new URL(call.path, "https://library.example.com");
    const rest = url.pathname.slice(`${BASE}/entries/${id}`.length);
    const reads = call.method === "GET";
    const body = (call.body ?? {}) as Body;
    const locale = (reads ? url.searchParams.get("locale") : body["locale"]) ?? null;
    const changeset = (reads ? url.searchParams.get("changeset") : body["changeset"]) ?? null;
    const key = `${String(changeset)}|${String(locale)}`;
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
    const changes = changesBetween(now.published, now.fields);
    if (rest === "/publish") {
      const next = { ...now, published: now.fields, at: ago(0), status: "published" };
      if (!dryRun) parts.set(key, next);
      return ok({ entry: view(next), draft: null, changes, sideEffects: [], warnings: [], links: { preview: null, admin: null, live: null }, undo: null }, dryRun ? "ct_publish" : undefined);
    }
    const patch = body as { set?: { [path: string]: JsonValue }; unset?: string[]; ops?: ListOp[] };
    const edits: Change[] = [
      ...Object.entries(patch.set ?? {}).map(([path, value]): Change => ({ kind: "set", path, value, base: undefined })),
      ...(patch.unset ?? []).map((path): Change => ({ kind: "unset", path, value: null, base: undefined })),
      ...(patch.ops ?? []).map((op): Change => ({ kind: "op", op })),
    ];
    const next = { ...now, fields: applyAsPatch(now.fields as JsonObject, edits) as Body, revision: now.revision + 1, at: ago(0), status: "changed" };
    if (!dryRun) parts.set(key, next);
    return ok({ entry: view(next), draft: { revision: next.revision, changedFields: changesBetween(next.published, next.fields).map((c) => c["path"] ?? null), conflicts: [] }, warnings: [] });
  };
}

/** Every changeset the fixtures know, each with its own page, and what the visitor decides about them kept in memory. */
function changesetPages(): (call: Call) => Promise<Answer> {
  const decided = new Map<string, { options: ChangesetOptions; comment: string | null; at: string }>();
  const after: { [action: string]: ChangesetOptions } = {
    "request-review": { state: "in_review" },
    approve: { state: "approved", approved: true },
    reject: { state: "open", rejected: true },
    publish: { state: "published" },
    schedule: { state: "scheduled" },
    abandon: { state: "abandoned" },
  };

  /** The changeset as decided: the fixtures' approval and rejection carry words and a time of their own. */
  const viewOf = (id: string): Body => {
    const decision = decided.get(id);
    const view = changesetView(id, decision?.options);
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
    const [, id = "", action = ""] = url.pathname.slice(BASE.length + 1).split("/");
    if (id === "") {
      const answer = await libraryHost()(call);
      const list = bodyOf(answer);
      if (list === null) return answer;
      const state = url.searchParams.get("awaitingMyReview") ? "in_review" : url.searchParams.get("state");
      const items = (list["items"] as Body[]).map((c) => ({ ...c, state: decided.get(c["id"] as string)?.options.state ?? c["state"] ?? null }));
      return ok({ ...list, items: items.filter((c) => state === null || c.state === state) });
    }
    if (!Object.hasOwn(changesetRecords, id)) return undefined;
    const host = changesetHost(id, decided.get(id)?.options);
    if (action === "" && call.method === "GET") return ok(viewOf(id));
    const next = Object.hasOwn(after, action) && call.method === "POST" ? after[action] : undefined;
    if (next === undefined) {
      const answer = await host(call);
      const diff = bodyOf(answer);
      return action === "diff" && diff !== null ? ok({ ...diff, review: viewOf(id)["review"] ?? null }) : answer;
    }
    const dryRun = url.searchParams.get("dryRun") === "true";
    if (dryRun) return (await host(call)) ?? ok(viewOf(id), `ct_${action}`);
    const comment = (call.body as Body | null)?.["comment"];
    const plan = action === "publish" ? bodyOf(await host(call)) : null;
    const before = decided.get(id);
    // Publishing or scheduling what was approved keeps its approval.
    const keeps = action === "publish" || action === "schedule";
    decided.set(id, keeps && before ? { ...before, options: { ...before.options, ...next } } : { options: next, comment: typeof comment === "string" && comment !== "" ? comment : null, at: ago(0) });
    return ok(plan === null ? viewOf(id) : { ...plan, changeset: viewOf(id) });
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

/**
 * One host over every fixture: each call goes to the fixture host that owns its path; access is all of theirs. The
 * scenes' own actions work (saving and publishing the image and Garden talk, deciding a changeset) and are gone on the
 * next load; entries the fixtures only list answer that they aren't found.
 */
export function libraryWorld(): Handler {
  const tree = libraryHost();
  const editor = editorHost();
  const assets = assetHost();
  const persons = peopleHost();
  const system = systemHost();
  const review = changesetHost(changesets.newsletter);
  const blossom = editable(assets, assetIds.blossom);
  const gardenTalk = editable(editor, ids.gardenTalk);
  const decisions = changesetPages();
  const assetIdSet = new Set<string>(Object.values(assetIds));

  const ops = new Set<string>();
  const permissions = new Set<string>();
  const ask: Call = { method: "GET", path: `${BASE}/access`, body: null, authorization: null, idempotencyKey: null, file: null, confirmToken: null };
  for (const host of [tree, editor, assets, persons, system, review]) {
    const answer = host(ask) as { body: { operations: string[]; permissions: string[] } } | undefined;
    answer?.body.operations.forEach((o) => ops.add(o));
    answer?.body.permissions.forEach((p) => permissions.add(p));
  }
  const access = accessOf({ operations: [...ops], permissions: [...permissions], approve: true });

  return (call: Call): Answer | Promise<Answer> => {
    const url = new URL(call.path, "https://library.example.com");
    const path = url.pathname.slice(BASE.length);
    const id = path.split("/")[2] ?? "";
    if (path === "/access") return { status: 200, body: access as Json };
    if (path === "/schema" || path.startsWith("/uploads")) return assets(call);
    if (path.startsWith("/users") || path.startsWith("/roles")) return persons(call);
    if (/^\/(webhooks|jobs|handlers|events\/types)/.test(path)) return system(call);
    if (path === `/entries/${ids.news}` && call.method === "GET") return { status: 200, body: newsPage };
    if (path.startsWith("/entries/") && id === assetIds.blossom) return blossom(call);
    if (path.startsWith("/entries/") && assetIdSet.has(id)) return assets(call);
    if (path.startsWith("/entries/") && id === ids.gardenTalk) return gardenTalk(call);
    if (path === "/entries" && call.method === "GET" && url.searchParams.getAll("type").some((t) => t === "image" || t === "document")) return assets(call);
    if (path.startsWith("/changesets")) return decisions(call);
    return tree(call);
  };
}
