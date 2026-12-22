// What the Statistics section reads from its addresses and its answers (docs/spec/13-admin.md#statistics). Which findings
// there are, what counts as rising or as a bot, and what a person may see are the core's; this only shapes what it says.
import type { AuthoringInput, AuthoringResult } from "@aronia-cms/client/authoring";

export type Findings = AuthoringResult<"statistics.findings">;
export type Finding = Findings["items"][number];
export type Collecting = Findings["collecting"];
export type Part = "people" | "search" | "bots";
export type SiteStatistics = AuthoringResult<"statistics.site">;
export type EntryStatistics = AuthoringResult<"statistics.entry">;
export type PageRow = AuthoringResult<"statistics.pages">["items"][number];
export type PageCounts = NonNullable<AuthoringResult<"statistics.pages">["counts"]>;
export type SearchRow = AuthoringResult<"statistics.searches">["items"][number];
export type MissingRow = AuthoringResult<"statistics.missing">["items"][number];

export type Days = NonNullable<AuthoringInput<"statistics.site">["days"]>;
export const DAYS: readonly Days[] = [7, 28, 90];
/** The period when the address names none. */
export const DEFAULT_DAYS: Days = 28;

export type PageFilter = Exclude<NonNullable<AuthoringInput<"statistics.pages">["filter"]>, "all">;
export const PAGE_FILTERS: readonly PageFilter[] = ["rising", "falling", "changedSinceAiSearch", "neverFetchedByAiSearch", "notUpdated", "readLess"];
export type SearchFilter = Exclude<NonNullable<AuthoringInput<"statistics.searches">["filter"]>, "all">;
export const SEARCH_FILTERS: readonly SearchFilter[] = ["withoutResults", "fewClicks"];

/** Every tab's: the period, left out for the usual one. */
export interface PeriodSearch {
  days?: Days;
}

/** Pages: the filter, the sort when it isn't by views, and the page whose panel is open. */
export interface PagesSearch extends PeriodSearch {
  filter?: PageFilter;
  sort?: "fetches";
  entry?: string;
  locale?: string;
}

/** Searches: the filter, and the search opened to what people chose. */
export interface SearchesSearch extends PeriodSearch {
  filter?: SearchFilter;
  term?: string;
}

/** Missing pages: who asked, when it isn't people. */
export interface MissingSearch extends PeriodSearch {
  by?: "bots";
}

type Raw = Record<string, unknown>;

const text = (value: unknown): string | undefined => (typeof value === "string" && value.length > 0 ? value : typeof value === "number" ? String(value) : undefined);

export function readPeriod(search: Raw): PeriodSearch {
  const days = DAYS.find((d) => d === Number(search["days"]));
  return days === undefined || days === DEFAULT_DAYS ? {} : { days };
}

export function readPagesSearch(search: Raw): PagesSearch {
  const period = readPeriod(search);
  // Reading less can't be told over 90 days (the fetches before them aren't kept): the core refuses it.
  const filter = PAGE_FILTERS.find((f) => f === search["filter"] && !(f === "readLess" && period.days === 90));
  const entry = text(search["entry"]);
  const locale = text(search["locale"]);
  return { ...period, ...(filter ? { filter } : {}), ...(search["sort"] === "fetches" ? { sort: "fetches" as const } : {}), ...(entry ? { entry } : {}), ...(entry && locale ? { locale } : {}) };
}

export function readSearchesSearch(search: Raw): SearchesSearch {
  const filter = SEARCH_FILTERS.find((f) => f === search["filter"]);
  const term = text(search["term"]);
  return { ...readPeriod(search), ...(filter ? { filter } : {}), ...(term ? { term } : {}) };
}

export function readMissingSearch(search: Raw): MissingSearch {
  return { ...readPeriod(search), ...(search["by"] === "bots" ? { by: "bots" as const } : {}) };
}

const DAY = 86_400_000;

/** The day `count` days after an ISO day, as an ISO day. Counts are kept by UTC day. */
export function dayAfter(day: string, count: number): string {
  return new Date(Date.parse(day) + count * DAY).toISOString().slice(0, 10);
}

/** Whether a part was counted all through the days before a period: only then can the two be compared. */
export function countedBefore(since: string | null, from: string, days: number): boolean {
  return since !== null && since <= dayAfter(from, -days);
}

export type Change = { kind: "new" } | { kind: "early" } | { kind: "none" } | { kind: "up" | "down"; by: number };

/**
 * How a change is said: in whole percent, "No change" within 2 %, and "New" past 500 % or where there was nothing before.
 * `before`: whether all of those days were counted. When they weren't, it is too early to say (a page isn't new because the
 * counting is); while that isn't known (null), and for what has no counts now either, nothing is said.
 */
export function changeOf(change: number | null, count: number, before: boolean | null): Change | null {
  if (change === null) return before === null || count === 0 ? null : { kind: before ? "new" : "early" };
  if (Math.abs(change) < 0.02) return { kind: "none" };
  if (change > 5) return { kind: "new" };
  return { kind: change > 0 ? "up" : "down", by: Math.abs(change) };
}

/** Whether nothing has been counted on the site at all. */
export function neverCounted(collecting: Collecting): boolean {
  return collecting.people.since === null && collecting.search.since === null && collecting.bots.since === null;
}

export type FindingGroup = "find" | "ai" | "old" | "other";

const GROUP_OF: { readonly [kind: string]: FindingGroup } = {
  searchWithoutResults: "find",
  searchFewClicks: "find",
  missingPage: "find",
  changedSinceAiSearch: "ai",
  missingForAi: "ai",
  notUpdated: "old",
};

/** The findings in To do's groups, in the core's order within each; a kind this admin doesn't know goes last. */
export function groupFindings(items: readonly Finding[]): { id: FindingGroup; items: Finding[] }[] {
  return (["find", "ai", "old", "other"] as const)
    .map((id) => ({ id, items: items.filter((f) => (GROUP_OF[f.kind] ?? "other") === id) }))
    .filter((g) => g.items.length > 0);
}
