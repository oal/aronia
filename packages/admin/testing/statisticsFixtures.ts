// The Statistics section's answers (docs/spec/10-platform.md#statistics), made from a few made-up pages, searches and addresses, for
// the stories, the tests and the demonstration (demo/statistics.ts). It keeps what is dismissed in memory; which findings
// there are is written here, not worked out: the rules are the core's.
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import type { Answer, Call, Handler, Json } from "./fakeHost.js";
import { accessOf } from "./fakeHost.js";
import { ids, libraryHost, manifest, type LibraryOptions } from "./fixtures.js";

const BASE = "/api/authoring/v1";
const DAY = 86_400_000;

type Finding = AuthoringResult<"statistics.findings">["items"][number];
type Collecting = AuthoringResult<"statistics.findings">["collecting"];
type Filter = "rising" | "falling" | "changedSinceAiSearch" | "neverFetchedByAiSearch" | "notUpdated" | "readLess";

export const statisticsOperations = [
  "statistics.bots",
  "statistics.dismiss",
  "statistics.entry",
  "statistics.findings",
  "statistics.missing",
  "statistics.pages",
  "statistics.referrers",
  "statistics.searches",
  "statistics.site",
] as const;

/** A redirect type, as a site's model has it. */
export const redirectTypeDef: Json = {
  key: "redirect",
  kind: "entry",
  name: "Redirect",
  label: "Redirect",
  redirects: true,
  titleField: "from",
  fields: [
    { key: "from", kind: "text", label: "From", required: true },
    { key: "to", kind: "link", label: "To", required: false, nullable: true },
    { key: "status", kind: "number", label: "Status", nullable: true },
    { key: "fromLocale", kind: "text", label: "Language", nullable: true },
  ],
};

export interface StatisticsPageSeed {
  id: string;
  type: string;
  title: string;
  locale?: string;
  path: string;
  /** People's views in 28 days, and how they moved from the 28 before (null: none then). */
  views: number;
  change: number | null;
  /** AI's fetches in 28 days. */
  fetches: number;
  /** Days ago: last published, and last fetched by an AI search bot (null: never). */
  published: number;
  fetched: number | null;
  filters?: readonly Filter[];
  searches?: readonly [term: string, clicks: number][];
}

export interface StatisticsSeed {
  site: string;
  origin: string;
  locale: string;
  pages: readonly StatisticsPageSeed[];
  findings: (ref: (id: string) => NonNullable<Finding["entry"]>, day: (ago: number) => string) => Finding[];
}

/** The library's: a page about opening hours everybody reads, a search nobody gets an answer to, a page AI has old. */
export const librarySeed: StatisticsSeed = {
  site: "main",
  origin: "https://library.example.com",
  locale: "en",
  pages: [
    { id: ids.hours, type: "landingPage", title: "Opening hours", path: "/opening-hours", views: 2412, change: 0.06, fetches: 318, published: 6, fetched: 19, filters: ["changedSinceAiSearch"], searches: [["opening hours", 141], ["open sunday", 63], ["easter", 22]] },
    { id: ids.home, type: "landingPage", title: "Home", path: "/", views: 1960, change: 0.01, fetches: 204, published: 41, fetched: 2 },
    { id: ids.gardenTalk, type: "eventPage", title: "Garden talk in April", path: "/garden-talk-in-april", views: 846, change: 1.9, fetches: 61, published: 9, fetched: 4, filters: ["rising"], searches: [["garden talk", 48]] },
    { id: ids.readingRoom, type: "newsStory", title: "New reading room opens", path: "/news/new-reading-room-opens", views: 590, change: null, fetches: 47, published: 17, fetched: 3 },
    { id: ids.contact, type: "landingPage", title: "Contact", path: "/contact", views: 402, change: -0.08, fetches: 52, published: 520, fetched: 5, filters: ["notUpdated"], searches: [["phone number", 19]] },
    { id: ids.volunteer, type: "landingPage", title: "Volunteer with us", path: "/volunteer-with-us", views: 318, change: -0.42, fetches: 88, published: 74, fetched: 8, filters: ["falling", "readLess"] },
    { id: ids.about, type: "landingPage", title: "About us", path: "/about-us", views: 251, change: 0.12, fetches: 73, published: 410, fetched: 11, filters: ["notUpdated"] },
    { id: ids.news, type: "newsList", title: "News", path: "/news", views: 184, change: -0.05, fetches: 0, published: 63, fetched: null, filters: ["neverFetchedByAiSearch"] },
  ],
  findings: (ref, day) => [
    { id: "f1", kind: "searchWithoutResults", count: 87, unit: "searches", locale: "en", term: "interlibrary loan", results: 0, clicks: 0 },
    { id: "f2", kind: "missingPage", count: 64, unit: "requests", locale: "en", path: "/hours", suggestion: ref(ids.hours) },
    { id: "f3", kind: "searchFewClicks", count: 52, unit: "searches", locale: "en", term: "meeting room", results: 6, clicks: 2 },
    { id: "f4", kind: "changedSinceAiSearch", count: 318, unit: "fetches", locale: "en", entry: ref(ids.hours), published: day(6), lastAiSearchFetch: { bot: "OAI-SearchBot", at: day(19) } },
    { id: "f5", kind: "missingForAi", count: 41, unit: "requests", locale: "en", path: "/events/garden-talk", suggestion: ref(ids.gardenTalk) },
    { id: "f6", kind: "notUpdated", count: 402, unit: "views", locale: "en", entry: ref(ids.contact), published: day(520) },
  ],
};

export interface StatisticsOptions extends LibraryOptions {
  /** A grant that doesn't reach the whole site: findings about its pages, no counts, and the rest refused. */
  limited?: boolean;
  /** Collecting, but with nothing in the period and nothing to do. */
  empty?: boolean;
  /** Nothing was ever counted. */
  neverCounted?: boolean;
  /** This host doesn't count, and why. */
  off?: "disabled" | "restored";
  /** Parts switched off. */
  partsOff?: readonly ("people" | "search" | "bots")[];
  /** Counting began this many days ago (a year by default). */
  since?: number;
  /** `statistics.entry` fails, or never answers. */
  entry?: "fails" | "hangs";
  /** Searches and missing addresses are all left out of their lists: too rare, or past a day's limit. */
  unlisted?: boolean;
  /** Long terms, addresses and titles, one of them with markup in it. */
  long?: boolean;
  /** The first page of Pages and Missing pages is empty, with more behind it. */
  reach?: boolean;
  /** The person only reads. */
  readsOnly?: boolean;
}

const LONG_TERM = "arbeidsmarkedsintegreringstiltaksrefusjonsordning for frivillige organisasjoner i kommunen";
const LONG_PATH = `/arkiv/2019/${"en-svaert-lang-adresse-uten-mellomrom-".repeat(4)}slutt`;

const ok = (body: unknown): Answer => ({ status: 200, body: body as Json });
const refused = (status: number, code: string, reason: string, detail: string, hint: string): Answer => ({ status, body: { type: "about:blank", title: "Refused", status, code, reason, detail, hint } });
const dayOf = (time: number): string => new Date(time).toISOString().slice(0, 10);
const sum = (values: readonly number[]): number => values.reduce((a, b) => a + b, 0);

/** `total` spread over the days: a week's rhythm, a slope, and a little unevenness that is the same every time. */
function spread(total: number, days: number, slope: number, seed: number): number[] {
  const weights = Array.from({ length: days }, (_, i) => {
    const weekend = (i + 2) % 7 < 2 ? 0.55 : 1;
    const uneven = 0.8 + 0.4 * (((i * 7919 + seed * 104_729) % 97) / 97);
    return weekend * uneven * Math.max(0.15, 1 + slope * (i / Math.max(1, days - 1) - 0.5));
  });
  const all = sum(weights);
  const values = weights.map((w) => Math.floor((w / all) * total));
  // What rounding left goes to the last days, so the days add up to the total.
  for (let i = days - 1, left = total - sum(values); left > 0; i = i === 0 ? days - 1 : i - 1, left--) values[i]!++;
  return values;
}

export function createStatisticsHost(seed: StatisticsSeed, options: StatisticsOptions = {}): (call: Call) => Answer {
  const dismissed = new Set<string>();
  const now = Date.now();
  const at = (ago: number): string => new Date(now - ago * DAY).toISOString();
  const pages = seed.pages.map((p, i) => (options.long && i === 0 ? { ...p, title: `${LONG_TERM} <img src=x onerror=alert(1)>` } : p)).map((p) => ({ ...p, locale: p.locale ?? seed.locale }));
  const ref = (page: (typeof pages)[number]) => ({ id: page.id, type: page.type, locale: page.locale, title: page.title, url: `${seed.origin}${page.path}` });
  const refOf = (id: string) => ref(pages.find((p) => p.id === id) ?? pages[0]!);
  const none = options.empty === true || options.neverCounted === true;
  const since = options.neverCounted ? null : dayOf(now - (options.since ?? 380) * DAY);
  const collecting: Collecting = {
    on: options.off === undefined,
    off: options.off ?? null,
    people: { on: !options.partsOff?.includes("people"), since, last: since === null ? null : dayOf(now) },
    search: { on: !options.partsOff?.includes("search"), since, last: since === null ? null : dayOf(now) },
    bots: { on: !options.partsOff?.includes("bots"), since, last: since === null ? null : dayOf(now) },
  };
  const findings = (): Finding[] => {
    if (none) return [];
    const all = seed.findings(refOf, at).map((f) => (options.long ? { ...f, ...(f.term ? { term: `${LONG_TERM} <b>${f.term}</b>` } : {}), ...(f.path ? { path: LONG_PATH } : {}) } : f));
    // About the whole site, or about pages: a limited grant has the ones about its pages.
    return all.filter((f) => !dismissed.has(f.id) && (!options.limited || f.entry));
  };

  return (call) => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname.slice(BASE.length);
    if (!path.startsWith("/statistics/")) return undefined;
    const q = url.searchParams;
    const site = q.get("site") ?? seed.site;
    const days = Number(q.get("days") ?? 28);
    const to = dayOf(now);
    const from = dayOf(now - (days - 1) * DAY);
    const scale = none ? 0 : days / 28;
    const period = { site, from, to };
    // Days before counting began hold nothing.
    const uncounted = Math.max(0, days - (options.since ?? 380));
    const series = (total: number, slope: number, n: number) => [...Array<number>(Math.min(days, uncounted)).fill(0), ...spread(Math.round(total * scale), Math.max(1, days - uncounted), slope, n)].slice(0, days);
    const viewsOf = (p: (typeof pages)[number], i: number) => series(p.views, p.change ?? 1.6, i + 1);
    const fetchesOf = (p: (typeof pages)[number], i: number) => series(p.fetches, -0.2, i + 31);
    const changeOf = (change: number | null) => (none || (options.since ?? 380) < 2 * days - 1 ? null : change);

    if (path === "/statistics/findings") return ok({ ...period, from: dayOf(now - 27 * DAY), items: findings(), limited: options.limited === true, collecting });
    if (path === "/statistics/findings/dismiss") {
      const body = (call.body ?? {}) as { finding?: string; undo?: boolean };
      const id = body.finding ?? "";
      if (body.undo) dismissed.delete(id);
      else dismissed.add(id);
      return ok({ site: seed.site, finding: id, dismissed: !body.undo, count: body.undo ? null : 1, until: body.undo ? null : new Date(now + 90 * DAY).toISOString() });
    }
    const entry = /^\/statistics\/entries\/(.+)$/.exec(path);
    if (entry) {
      if (options.entry === "fails") return refused(500, "internal", "internal", "The counts couldn't be read.", "Try again.");
      const id = decodeURIComponent(entry[1]!);
      const i = pages.findIndex((p) => p.id === id && (q.get("locale") === null || p.locale === q.get("locale")));
      const page = pages[i];
      if (!page) {
        // An entry with no counts: a page nobody has read yet, or one with no address.
        const zero = Array<number>(days).fill(0);
        return ok({ ...period, entry: { id, type: "landingPage", locale: q.get("locale") ?? seed.locale, title: null, url: null }, published: null, views: 0, entrances: 0, change: null, viewSeries: zero, publishes: [], fetches: 0, fetchSeries: zero, fetchesByKind: { person: 0, aiSearch: 0, training: 0 }, bots: [], searches: [] });
      }
      const viewSeries = viewsOf(page, i);
      const fetchSeries = fetchesOf(page, i);
      const fetches = sum(fetchSeries);
      const person = Math.round(fetches * 0.55);
      const aiSearch = Math.round(fetches * 0.28);
      const bot = (name: string, ago: number | null, share: number) => ({ bot: name, kind: "aiSearch", fetches: Math.round(aiSearch * share), lastFetched: ago === null ? null : at(ago), since: ago === null ? "never" : ago > page.published ? "before" : "after" });
      return ok({
        ...period,
        entry: ref(page),
        published: at(page.published),
        views: sum(viewSeries),
        entrances: Math.round(sum(viewSeries) * 0.6),
        change: changeOf(page.change),
        viewSeries,
        publishes: [page.published + 11, page.published].filter((d) => d >= 1 && d <= days).map((d) => ({ at: at(d) })),
        fetches,
        fetchSeries,
        fetchesByKind: { person, aiSearch, training: fetches - person - aiSearch },
        bots: none ? [] : [bot("OAI-SearchBot", page.fetched, 0.6), bot("Claude-SearchBot", page.fetched === null ? null : Math.max(1, page.published - 2), 0.4), bot("PerplexityBot", null, 0)],
        searches: none ? [] : (page.searches ?? []).map(([term, clicks]) => ({ term, clicks: Math.round(clicks * scale) })),
      });
    }
    if (path === "/statistics/pages") {
      const filter = q.get("filter");
      const rows = pages.map((p, i) => {
        const viewSeries = viewsOf(p, i);
        return { p, item: { entry: ref(p), views: sum(viewSeries), change: changeOf(p.change), viewSeries, fetches: sum(fetchesOf(p, i)), published: at(p.published), lastAiSearchFetch: p.fetched === null ? null : { bot: "OAI-SearchBot", at: at(p.fetched) } } };
      });
      if (options.reach && !q.get("cursor")) return ok({ ...period, items: [], counts: null, cursor: "next" });
      const count = (f: Filter) => (none ? 0 : pages.filter((p) => p.filters?.includes(f)).length);
      const shown = rows
        .filter(({ p }) => !filter || filter === "all" || (!none && p.filters?.includes(filter as Filter)))
        .map(({ item }) => item)
        .sort((a, b) => (q.get("sort") === "fetches" ? b.fetches - a.fetches : b.views - a.views));
      const limit = Number(q.get("limit") ?? 50);
      return ok({
        ...period,
        items: shown.slice(0, limit),
        counts: options.limited ? null : { all: pages.length, rising: count("rising"), falling: count("falling"), changedSinceAiSearch: count("changedSinceAiSearch"), neverFetchedByAiSearch: count("neverFetchedByAiSearch"), notUpdated: count("notUpdated"), readLess: days === 90 ? null : count("readLess") },
        cursor: null,
      });
    }
    // The rest is about the whole site.
    if (options.limited) return refused(403, "refused", "missingPermission", "Reading the whole site's statistics needs 'statistics.read' on all of the site.", "Ask an administrator for a role that reaches the whole site.");
    if (path === "/statistics/site") {
      const viewSeries = pages.map(viewsOf).reduce((a, b) => a.map((v, i) => v + (b[i] ?? 0)));
      const fetchSeries = pages.map(fetchesOf).reduce((a, b) => a.map((v, i) => v + (b[i] ?? 0)));
      return ok({ ...period, collecting, views: sum(viewSeries), entrances: Math.round(sum(viewSeries) * 0.55), change: changeOf(0.08), viewSeries, fetches: sum(fetchSeries), fetchesChange: changeOf(0.31), fetchSeries });
    }
    if (path === "/statistics/searches") {
      const row = (term: string, searches: number, results: number, clicks: number, entries: [string, number][] = []) => {
        const n = Math.max(1, Math.round(searches * scale));
        return { term, locale: seed.locale, searches: n, results, withoutResults: results === 0 ? n : 0, clicks: Math.min(n, Math.round(clicks * scale)), clickRate: clicks / searches, entries: entries.map(([id, c]) => ({ entry: refOf(id), clicks: Math.round(c * scale) })) };
      };
      const [a, b, c] = seed.pages;
      const all = none
        ? []
        : [
            row("opening hours", 184, 4, 152, a ? [[a.id, 141], [b?.id ?? a.id, 11]] : []),
            row(options.long ? `${LONG_TERM} <script>alert(1)</script>` : "interlibrary loan", 87, 0, 0),
            row("open sunday", 71, 3, 63, a ? [[a.id, 63]] : []),
            row("garden talk", 58, 2, 48, c ? [[c.id, 48]] : []),
            row("meeting room", 52, 6, 2, b ? [[b.id, 2]] : []),
            row("3d printer", 34, 0, 0),
            row("phone number", 22, 5, 19),
          ];
      const filter = q.get("filter");
      const items = (options.unlisted ? [] : all).filter((s) => (filter === "withoutResults" ? s.results === 0 : filter === "fewClicks" ? s.results > 0 && s.clickRate < 0.1 : true));
      return ok({ ...period, items, hidden: { searches: none ? 0 : 143 }, other: { searches: options.long ? 1204 : 0 }, cursor: null });
    }
    if (path === "/statistics/missing") {
      if (options.reach && !q.get("cursor")) return ok({ ...period, items: [], other: { requests: 0 }, cursor: "next" });
      const bots = q.get("by") === "bots";
      const row = (address: string, requests: number, by: [string, string][] = []) => ({ path: address, locale: seed.locale, requests: Math.round(requests * scale), bots: by.map(([bot, kind]) => ({ bot, kind, requests: Math.round((requests * scale) / by.length) })), resolves: false });
      const items = none || options.unlisted
        ? []
        : bots
          ? [row("/events/garden-talk", 41, [["GPTBot", "training"], ["OAI-SearchBot", "aiSearch"]]), row(options.long ? LONG_PATH : "/feed.xml", 38, [["other", "other"]]), row("/llms.txt", 17, [["ClaudeBot", "training"], ["PerplexityBot", "aiSearch"], ["GPTBot", "training"]])]
          : [row(options.long ? LONG_PATH : "/hours", 64), row("/summer-reading-2025", 29), row("/contact-us", 21), row("/jobs", 12)];
      return ok({ ...period, items, other: { requests: options.long || options.unlisted ? 312 : 0 }, cursor: null });
    }
    if (path === "/statistics/referrers") {
      const n = (v: number) => Math.round(v * scale);
      const groups = [["search", 1842], ["direct", 1311], ["other", 296], ["social", 214], ["ai", 171]] as const;
      const hosts = [["google.com", "search", "Google", 1604], ["bing.com", "search", "Bing", 171], ["facebook.com", "social", "Facebook", 158], ["chatgpt.com", "ai", "ChatGPT", 122], ["www.example.org", "other", null, 96], ["duckduckgo.com", "search", "DuckDuckGo", 67], ["claude.ai", "ai", "Claude", 38], ["school.example.net", "other", null, 31], ["instagram.com", "social", "Instagram", 30], ["perplexity.ai", "ai", "Perplexity", 11]] as const;
      return ok({ ...period, entrances: none ? 0 : n(sum(groups.map((g) => g[1]))), groups: groups.map(([group, v]) => ({ group, entrances: n(v) })), hosts: none ? [] : hosts.map(([host, group, name, v]) => ({ host, group, name, entrances: n(v) })), other: { entrances: n(42) } });
    }
    if (path === "/statistics/bots") {
      const kinds = [
        ["person", [["ChatGPT-User", 388, 0.44], ["Claude-User", 74, 0.2]]],
        ["aiSearch", [["OAI-SearchBot", 142, -0.12], ["Claude-SearchBot", 61, null], ["PerplexityBot", 33, 0.01]]],
        ["training", [["GPTBot", 96, 0.08], ["ClaudeBot", 49, -0.3]]],
        ["search", [["Googlebot", 512, 0.02], ["bingbot", 130, -0.05]]],
        ["other", [["other", 88, 0.6]]],
      ] as const;
      return ok({ ...period, kinds: kinds.map(([kind, bots]) => ({ kind, fetches: Math.round(sum(bots.map((b) => b[1])) * scale), bots: none ? [] : bots.map(([bot, v, change], i) => ({ bot, fetches: Math.round(v * scale), change: changeOf(change), lastDay: dayOf(now - (i + 1) * DAY) })) })) });
    }
    return undefined;
  };
}

/** The library with the module on: its access names the operations, and its model has a redirect type. */
export function statisticsHost(options: StatisticsOptions = {}): Handler {
  const library = libraryHost(options);
  const statistics = createStatisticsHost(librarySeed, options);
  return (call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname.slice(BASE.length);
    if (options.entry === "hangs" && path.startsWith("/statistics/entries/")) return new Promise<Answer>(() => {});
    const answer = statistics(call);
    if (answer !== undefined) return answer;
    if (path === "/access") {
      const base = library(call) as { body: { [key: string]: Json } };
      const operations = (base.body["operations"] as string[]).filter((o) => !options.readsOnly || !/^(entries\.(create|update|unpublish|delete)|changesets\.create)$/.test(o));
      return { status: 200, body: accessOf({ ...base.body, operations: [...operations, ...statisticsOperations.filter((o) => !options.readsOnly || o !== "statistics.dismiss")] }) };
    }
    if (path === "/schema") return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: { ...(manifest as { [key: string]: Json }), types: [...(manifest as { types: Json[] }).types, redirectTypeDef] } } };
    return library(call);
  };
}
