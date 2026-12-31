// Where an entry is used, for the dialog that deletes or unpublishes it: the stories' and the tests' host.
import { accessOf, problem, type Answer, type Call, type Handler, type Json } from "./fakeHost.js";
import { changesets, ids, libraryHost } from "./fixtures.js";

const BASE = "/api/authoring/v1";

/** The entry acted on. */
export const USED = ids.hours;

/** A reference to it, as entries.whereUsed answers it: published and optional unless said otherwise. */
export function useOf(id: string, title: string | null, extra: { type?: string; kind?: string; required?: boolean; published?: boolean; locale?: string | null; path?: string; changeset?: string | null } = {}): Json {
  const { type = "landingPage", kind = "asset", required = false, published = true, locale = "en", path = "image", changeset = null } = extra;
  return {
    from: { id, type, sys: { title, url: null } },
    to: { id: USED, type: "image", sys: { title: "Opening hours", url: null } },
    locale,
    path,
    kind,
    required,
    published,
    draft: !published,
    changeset,
    summary: { id, type, locale, title, status: published ? "published" : "unpublished", site: "main", url: null, locales: ["en", "nb"], parent: null, updatedAt: "2026-11-01T00:00:00Z" },
  };
}

export const useIds = [ids.gardenTalk, ids.about, ids.home, ids.news, ids.board] as const;

export interface UsedOptions {
  uses?: readonly Json[];
  /** There are more after these, however many are read. */
  more?: boolean;
  /** Reading the uses never answers, or fails. */
  reading?: "waits" | "fails";
  /** The core refuses the act: published content must have the entry. */
  refused?: boolean;
  /** The act is refused when it is pressed, though its dry run wasn't: something came to use the entry meanwhile. */
  refusedLater?: { uses: readonly Json[] };
  /** Refused for something else than what uses it: pages under it that are on the site. */
  liveChildren?: boolean;
  /** What the request (`changesets.april`) changes, as changesets.get lists its entries. */
  request?: readonly Json[];
  /** The entry isn't on the site. */
  notLive?: boolean;
}

/** The library with one entry (`USED`) used as `options` say, and its delete and unpublish, tried and for real. */
export function usedHost(options: UsedOptions = {}): Handler {
  const library = libraryHost();
  let uses = options.uses ?? [];
  const entry: Json = {
    id: USED,
    type: "image",
    locale: null,
    sys: { site: "main", version: null, revision: 3, status: options.notLive ? "unpublished" : "published", title: "Opening hours", url: null, locales: [], createdAt: "2026-01-01T00:00:00Z", updatedAt: "2026-11-01T00:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null },
    fields: {},
  };
  return (call: Call): Answer | Promise<Answer> => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations: ["access.mine", "entries.get", "entries.find", "entries.whereUsed", "entries.delete", "entries.unpublish", "schema.get", "sites.list"] }) };
    if (path === `${BASE}/entries/${USED}` && call.method === "GET") return { status: 200, body: entry };
    if (path === `${BASE}/entries/${USED}/references`) {
      if (options.reading === "waits") return new Promise<Answer>(() => undefined);
      if (options.reading === "fails") return { status: 503, body: { type: "about:blank", title: "Unavailable", status: 503, code: "unavailable", reason: "unavailable", detail: "The host is restarting.", hint: null } };
      return { status: 200, body: { items: [...uses], next: options.more ? "more" : null } };
    }
    if (path === `${BASE}/entries/${USED}/delete` || path === `${BASE}/entries/${USED}/unpublish`) {
      if (options.liveChildren) return problem(422, "validation", "liveChildren", "Pages under it are on the site.", "Take those pages off the site first.");
      if (options.refusedLater && new URL(call.path, "https://cms.example.com").searchParams.get("dryRun") === null) uses = options.refusedLater.uses;
      if (options.refused || (options.refusedLater && uses === options.refusedLater.uses)) return problem(422, "validation", "referenced", `Published content requires '${USED}': 'image' of '${ids.gardenTalk}' (en).`, "Change or unpublish those entries first.");
      return { status: 200, headers: { "aronia-confirm-token": "ct_uses" }, body: { entry, draft: null, changes: [], sideEffects: [], warnings: [], links: { preview: null, admin: null, live: null }, undo: null } };
    }
    if (options.request && path === `${BASE}/changesets/${changesets.april}`) {
      const { request } = options;
      return Promise.resolve(library(call)).then((answer) => (answer?.status === 200 ? { ...answer, body: { ...(answer.body as { [key: string]: Json }), entries: [...request] } } : answer)) as Promise<Answer>;
    }
    return library(call);
  };
}

/** An entry of a request, as changesets.get lists it: the fields it changes, or what it does to the whole entry. */
export function requestEntry(id: string, change: { fields?: readonly string[]; locale?: string | null; kind?: "delete" | "unpublish" }): Json {
  const { fields = [], locale = "en", kind } = change;
  return { id, type: "landingPage", title: "Changed there", created: false, parts: fields.length > 0 ? [{ locale, revision: 2, changedFields: [...fields], conflicts: [] }] : [], changes: kind ? [{ kind, locale: null }] : [] };
}
