// The library's redirects for the stories, the tests and the demonstration: some made by people, some left by pages that
// moved, answered as redirects.list and redirects.check answer them. A small stand-in for the core over a few addresses,
// with what is created, published, deleted and restored kept in memory. Never imported by the app.
import type { AddressCheck, AddressStep, RedirectItem } from "../src/model/redirects.js";
import type { Answer, Call, Handler, Json } from "./fakeHost.js";
import { accessOf } from "./fakeHost.js";
import { ago, ids, inHours, libraryHost, manifest, people, type LibraryOptions } from "./fixtures.js";
import { redirectTypeDef } from "./statisticsFixtures.js";

const BASE = "/api/authoring/v1";
const ORIGIN = "https://library.example.com";
const DAY = 24 * 60;

interface Page {
  id: string;
  type: string;
  title: string;
  url: string;
  live: boolean;
  visibility?: string[][];
}

const pages: readonly Page[] = [
  { id: ids.home, type: "landingPage", title: "Home", url: "/", live: true },
  { id: ids.hours, type: "landingPage", title: "Opening hours", url: "/opening-hours", live: true },
  { id: ids.gardenTalk, type: "eventPage", title: "Garden talk in April", url: "/garden-talk-in-april", live: true },
  { id: ids.readingRoom, type: "newsStory", title: "New reading room opens", url: "/news/new-reading-room-opens", live: true },
  { id: ids.contact, type: "landingPage", title: "Contact", url: "/contact", live: true },
  { id: ids.volunteer, type: "landingPage", title: "Volunteer with us", url: "/volunteer-with-us", live: true },
  { id: ids.about, type: "landingPage", title: "About us", url: "/about-us", live: true },
  { id: ids.news, type: "newsList", title: "News", url: "/news", live: true },
  { id: ids.staffRoom, type: "landingPage", title: "Staff room", url: "/staff-room", live: true, visibility: [["staff"]] },
  { id: ids.board, type: "landingPage", title: "Board members", url: "/board-members", live: false },
];

interface Made {
  id: string;
  from: string;
  /** A page's id, or an address; null for 410 (gone). */
  to: string | null;
  status: number;
  state: "unpublished" | "published" | "changed";
  by: Json;
  at: string;
  deleted?: boolean;
}

interface Left {
  from: string;
  page: string;
  moved: string;
  until: string;
}

export const redirectIds = {
  catalogue: "0195f3b0-0000-7000-8000-00000000d001",
  fair: "0195f3b0-0000-7000-8000-00000000d002",
  springFair: "0195f3b0-0000-7000-8000-00000000d003",
  summer: "0195f3b0-0000-7000-8000-00000000d004",
  talks: "0195f3b0-0000-7000-8000-00000000d005",
  whenOpen: "0195f3b0-0000-7000-8000-00000000d006",
  exhibition: "0195f3b0-0000-7000-8000-00000000d007",
  gone: "0195f3b0-0000-7000-8000-00000000d008",
  draftGone: "0195f3b0-0000-7000-8000-00000000d009",
  chainGone: "0195f3b0-0000-7000-8000-00000000d00a",
} as const;

const seed = (): Made[] => [
  { id: redirectIds.catalogue, from: "/catalogue", to: "https://catalogue.example.org/", status: 302, state: "published", by: people.nora, at: ago(12 * DAY) },
  { id: redirectIds.fair, from: "/fair", to: "/spring-fair", status: 301, state: "published", by: people.kari, at: ago(3 * DAY) },
  { id: redirectIds.springFair, from: "/spring-fair", to: "/fair", status: 301, state: "published", by: people.claude, at: ago(2 * DAY) },
  { id: redirectIds.summer, from: "/summer-reading-2025", to: ids.news, status: 301, state: "unpublished", by: people.ola, at: ago(35) },
  { id: redirectIds.talks, from: "/talks/*", to: ids.gardenTalk, status: 302, state: "changed", by: people.ola, at: ago(5 * 60) },
  { id: redirectIds.whenOpen, from: "/when-open", to: "/visit/opening-hours", status: 301, state: "published", by: people.nora, at: ago(200 * DAY) },
  { id: redirectIds.exhibition, from: "/winter-exhibition", to: ids.news, status: 301, state: "published", by: people.kari, at: ago(30 * DAY), deleted: true },
  { id: redirectIds.gone, from: "/old-promo", to: null, status: 410, state: "published", by: people.ola, at: ago(8 * DAY) },
  { id: redirectIds.draftGone, from: "/draft-gone", to: null, status: 410, state: "unpublished", by: people.ola, at: ago(2 * DAY) },
  { id: redirectIds.chainGone, from: "/a-gone", to: "/old-promo", status: 301, state: "published", by: people.kari, at: ago(6 * DAY) },
];

const left = (): Left[] => [
  { from: "/board", page: ids.board, moved: ago(90 * DAY), until: inHours(275 * 24) },
  { from: "/events/garden-talk-in-april", page: ids.gardenTalk, moved: ago(20 * DAY), until: inHours(345 * 24) },
  { from: "/visit/contact", page: ids.contact, moved: ago(40 * DAY), until: inHours(325 * 24) },
  { from: "/visit/opening-hours", page: ids.hours, moved: ago(40 * DAY), until: inHours(325 * 24) },
];

export interface RedirectStore {
  /** Answers the two reads, and publishes, deletes and restores of the redirects it holds; anything else is undefined. */
  handler: (call: Call) => Answer | undefined;
  /** Keeps a redirect entry, from its fields. */
  put: (id: string, fields: { [field: string]: Json }, state?: Made["state"]) => void;
  /** What happened to one of its entries. */
  note: (id: string, action: "publish" | "delete" | "restore") => void;
  /** Its entries, as a directory of openable entries has them. */
  rows: () => { id: string; status: Made["state"]; title: string; updatedAt: string; deleted: boolean; fields: { [field: string]: Json } }[];
}

export function createRedirectStore(options: { site?: string; empty?: boolean; titleOf?: (id: string) => string | null } = {}): RedirectStore {
  const site = options.site ?? "main";
  const made = options.empty ? [] : seed();
  const moved = options.empty ? [] : left();
  // A page of the picker's own fixtures isn't among the addresses above; any will do.
  const pageOf = (id: string): Page | null =>
    pages.find((p) => p.id === id) ?? (/^[0-9a-f-]{36}$/.test(id) ? { id, type: "eventPage", title: options.titleOf?.(id) ?? "Garden talk in April", url: "/garden-talk-in-april", live: true } : null);
  const target = (to: string | null): RedirectItem["to"] => {
    if (to === null) return null;
    const page = pageOf(to);
    return page ? { entry: page.id, type: page.type, title: page.title, url: page.live ? page.url : null, live: page.live } : { entry: null, type: null, title: null, url: to, live: null };
  };
  const ofMade = (m: Made): RedirectItem => ({
    origin: "manual",
    from: m.from,
    locale: null,
    status: m.status,
    to: target(m.to),
    entry: {
      id: m.id,
      type: "redirect",
      locale: null,
      title: m.from,
      status: m.state,
      site,
      url: null,
      locales: [],
      parent: null,
      updatedAt: m.at,
      statuses: [{ locale: null, status: m.state }],
      lastEdit: { at: m.at, by: m.by as unknown as NonNullable<NonNullable<RedirectItem["entry"]>["lastEdit"]>["by"] },
      deleted: m.deleted === true,
      leases: [],
    },
  });
  const ofLeft = (l: Left): RedirectItem => ({ origin: "moved", from: l.from, locale: "en", status: 301, to: target(l.page), movedAt: l.moved, expiresAt: l.until });

  const list = (q: URLSearchParams): RedirectItem[] => {
    const status = q.get("status");
    const text = (q.get("q") ?? "").replace(ORIGIN, "").toLowerCase();
    const mine = q.get("editedBy") === "me";
    const people_ = made
      .filter((m) => (status === "deleted" ? m.deleted : !m.deleted) && (!mine || (m.by as { id: string }).id === people.ola.id))
      .filter((m) => status === null || status === "deleted" || (status === "draft" ? m.state !== "published" : status !== "scheduled" && m.state === status))
      .sort((a, b) => (a.from < b.from ? -1 : 1))
      .map(ofMade);
    const history = status !== null || mine ? [] : moved.map(ofLeft);
    const all = q.get("origin") === "manual" ? people_ : q.get("origin") === "moved" ? history : [...people_, ...history];
    return all.filter((r) => text === "" || [r.from, r.to?.title, r.to?.url].some((v) => v?.toLowerCase().includes(text)));
  };

  const check = (address: string): AddressCheck => {
    const steps: AddressStep[] = [];
    const done = (outcome: AddressCheck["outcome"]): AddressCheck => ({ site, outcome, steps });
    let at = address.startsWith(ORIGIN) ? new URL(address).pathname : address.split(/[?#]/)[0]!;
    const seen = new Set<string>();
    for (;;) {
      if (/^https?:/.test(at)) {
        steps.push({ address: at, locale: null });
        return done("elsewhere");
      }
      if (at.length > 1) at = at.replace(/\/+$/, "");
      if (seen.has(at)) {
        steps.push({ address: at, locale: "en" });
        return done("loop");
      }
      seen.add(at);
      const page = pages.find((p) => p.live && p.url === at);
      if (page) {
        steps.push({ address: at, locale: "en", page: { id: page.id, type: page.type, title: page.title, url: page.url, locale: "en", visibility: page.visibility ?? [] } });
        return done("page");
      }
      const covers = (m: Made) => !m.deleted && (m.from === at || (m.from.endsWith("/*") && at.startsWith(m.from.slice(0, -1))));
      const manual = made.find((m) => m.state !== "unpublished" && covers(m));
      const old = manual ? undefined : moved.find((l) => l.from === at);
      if (!manual && !old) {
        const waiting = made.find((m) => m.state === "unpublished" && covers(m));
        steps.push({ address: at, locale: "en", ...(waiting ? { waiting: ofMade(waiting) } : {}) });
        return done("nothing");
      }
      const item = manual ? ofMade(manual) : ofLeft(old!);
      const location = item.to?.url ?? null;
      const step: AddressStep = {
        address: at,
        locale: "en",
        redirect: { origin: item.origin, from: item.from!, status: item.status, location, ...(item.entry ? { entry: item.entry } : {}), ...(item.movedAt ? { movedAt: item.movedAt } : {}), ...(item.expiresAt ? { expiresAt: item.expiresAt } : {}) },
      };
      steps.push(step);
      if (location === null) return done("gone");
      at = location;
    }
  };

  const store: RedirectStore = {
    put(id, fields, state = "unpublished") {
      const to = fields["to"] as { kind?: string; href?: string; ref?: { id?: string } } | null | undefined;
      const status = typeof fields["status"] === "number" ? fields["status"] : 301;
      const known = made.find((m) => m.id === id);
      const next: Made = {
        id,
        from: typeof fields["from"] === "string" ? fields["from"] : "",
        to: status === 410 ? null : to?.ref?.id ?? to?.href ?? "/",
        status,
        state: known && known.state !== "unpublished" ? "changed" : state,
        by: people.ola,
        at: new Date().toISOString(),
      };
      if (known) Object.assign(known, next);
      else made.push(next);
    },
    note(id, action) {
      const row = made.find((m) => m.id === id);
      if (!row) return;
      if (action === "publish") row.state = "published";
      else row.deleted = action === "delete";
    },
    rows: () =>
      made.map((m) => ({
        id: m.id,
        status: m.state,
        title: m.from,
        updatedAt: m.at,
        deleted: m.deleted === true,
        fields: {
          from: m.from,
          ...(m.to === null ? {} : { to: pageOf(m.to) ? { kind: "internal", ref: { id: m.to, type: pageOf(m.to)!.type }, anchor: null, query: null } : { kind: "external", href: m.to } }),
          status: m.status,
          fromLocale: null,
        },
      })),
    handler(call) {
      const url = new URL(call.path, ORIGIN);
      const path = url.pathname.slice(BASE.length);
      const ok = (body: unknown, headers?: { [name: string]: string }): Answer => ({ status: 200, body: body as Json, ...(headers ? { headers } : {}) });
      if (path === "/redirects") {
        const all = list(url.searchParams);
        const start = Number(url.searchParams.get("cursor") ?? 0);
        const size = Number(url.searchParams.get("limit") ?? 50);
        return ok({ site, changeset: url.searchParams.get("changeset"), items: all.slice(start, start + size), next: start + size < all.length ? String(start + size) : null });
      }
      if (path === "/redirects/check") return ok(check(url.searchParams.get("address") ?? "/"));
      return undefined;
    },
  };
  return store;
}

export interface RedirectsOptions extends LibraryOptions {
  /** No redirects at all. */
  noRedirects?: boolean;
  /** Reads only: nothing to create, publish or delete. */
  readsOnly?: boolean;
}

/** The library with a redirect type in its model, and the redirects above. */
export function redirectsHost(options: RedirectsOptions = {}): Handler {
  const library = libraryHost(options);
  const store = createRedirectStore({ empty: options.noRedirects === true });
  let next = 0;
  return (call) => {
    const url = new URL(call.path, ORIGIN);
    const path = url.pathname.slice(BASE.length);
    const dry = url.searchParams.get("dryRun") === "true";
    const answer = store.handler(call);
    if (answer !== undefined) return answer;
    if (path === "/access") {
      const base = library(call) as { body: { [key: string]: Json } };
      const operations = (base.body["operations"] as string[]).filter((o) => !options.readsOnly || !/^entries\.(create|update|unpublish|delete|restore)$/.test(o));
      return { status: 200, body: accessOf({ ...base.body, operations: [...operations, "redirects.list", "redirects.check", ...(options.readsOnly ? [] : ["entries.publish"])] }) };
    }
    if (path === "/schema") return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: { ...(manifest as { [key: string]: Json }), types: [...(manifest as { types: Json[] }).types, redirectTypeDef] } } };
    if (path === "/entries" && call.method === "POST" && (call.body as { type?: string }).type === "redirect") {
      const fields = (call.body as { fields: { [field: string]: Json } }).fields;
      const id = `0195f3b0-0000-7000-8000-00000000d1${(++next).toString(16).padStart(2, "0")}`;
      store.put(id, fields);
      return { status: 201, body: { entry: { id, type: "redirect", locale: null, sys: { site: "main", title: fields["from"] ?? null, status: "unpublished", revision: 1 }, fields }, draft: null, changes: [], sideEffects: [], warnings: [] } };
    }
    const action = /^\/entries\/([^/]+)\/(publish|delete|restore)$/.exec(path);
    const row = action ? store.rows().find((r) => r.id === action[1]) : undefined;
    if (row) {
      if (!dry) store.note(row.id, action![2] as "publish" | "delete" | "restore");
      return {
        status: 200,
        ...(dry ? { headers: { "aronia-confirm-token": `ct_${action![2]}` } } : {}),
        body: { entry: { id: row.id, type: "redirect", locale: null, sys: { site: "main", title: row.title, status: "published", revision: 2 }, fields: row.fields }, draft: null, changes: [{ path: "from", before: null, after: row.title }], sideEffects: [], warnings: [], links: { preview: null, admin: null, live: null }, undo: null },
      };
    }
    return library(call);
  };
}
