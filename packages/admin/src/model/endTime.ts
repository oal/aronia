// What stands in the way of an end time (docs/spec/03-content-model.md#publish-until), read from the core's refusal of one, or from
// the takedown it recorded as failed: which entries, by id, and how each is in the way. Holds no rule: a refusal it doesn't
// know is shown as the core says it.
import { isAroniaError } from "@aronia-cms/client";
import { endTimes, type EndTimed } from "./publishUntil.js";

/** How an entry is in the way of another's end time. */
export type InTheWay =
  /** Live content that requires it. */
  | "needs"
  /** A live page under it. */
  | "below"
  /** A live page mounted on it. */
  | "mounted"
  /** It needs this one, or is under it, and stays longer. */
  | "staysLonger"
  /** This one needs it, or is under it, and it is taken down sooner. */
  | "endsSooner";

export interface Blocker {
  entry: string;
  locale: string | null;
  how: InTheWay;
}

export type EndRefused =
  | { kind: "entries"; /** The entry whose end time it is, where the core says. */ own: string | null; blockers: readonly Blocker[] }
  /** The time isn't after now, or after the time it goes live. */
  | { kind: "passed" }
  /** A scheduled changeset could no longer publish. */
  | { kind: "breaks"; changeset: { id: string; title: string | null; publishAt: string | null } };

interface ErrorLike {
  pointer?: unknown;
  code?: unknown;
  entry?: unknown;
  target?: unknown;
  locale?: unknown;
}

const text = (value: unknown): string | null => (typeof value === "string" && value !== "" ? value : null);

const NAMED: { readonly [reason: string]: InTheWay } = { referenced: "needs", liveChildren: "below", mountInUse: "mounted" };

/** Reasons only an end time is refused for. The others may stop a publish without one too. */
const OWN_REASONS = ["publishUntilConflict", "publishUntilPassed"];

function read(reason: unknown, errors: readonly ErrorLike[], facts: { readonly [key: string]: unknown }): EndRefused | null {
  // Where an approval is needed, the core names that first and what else is wrong among the errors.
  if (reason === "approvalRequired") {
    const code = errors.map((e) => text(e.code)).find((c) => c !== null && (c in NAMED || OWN_REASONS.includes(c)));
    return code ? read(code, errors.filter((e) => e.code === code), facts) : null;
  }
  if (reason === "publishUntilPassed" || (reason === "badInput" && errors.some((e) => e.pointer === "/publishUntil"))) return { kind: "passed" };
  if (reason === "breaksScheduled") {
    const broken = facts["changeset"] as { [key: string]: unknown } | null | undefined;
    const id = text(broken?.["id"]);
    return id === null ? null : { kind: "breaks", changeset: { id, title: text(broken?.["title"]), publishAt: text(broken?.["publishAt"]) } };
  }
  if (reason === "publishUntilConflict") {
    const own = text(facts["entry"]);
    const other = text(facts["other"]);
    if (other === null) return null;
    // The error is about the entry that would be left without what it needs: the one that stays longer.
    const how = errors.some((e) => e.target === other) ? "endsSooner" : "staysLonger";
    return { kind: "entries", own, blockers: [{ entry: other, locale: text(errors[0]?.locale), how }] };
  }
  const how = typeof reason === "string" ? NAMED[reason] : undefined;
  if (how === undefined) return null;
  const blockers = new Map<string, Blocker>();
  for (const e of errors) {
    const entry = text(e.target) ?? (how === "mounted" ? text(e.entry) : null);
    if (entry !== null && !blockers.has(entry)) blockers.set(entry, { entry, locale: text(e.locale), how });
  }
  return blockers.size === 0 ? null : { kind: "entries", own: null, blockers: [...blockers.values()] };
}

/** An end time that has passed without its takedown: the whole entry's, or a language's. */
export interface Failed {
  locale: string | null;
  at: string | null;
  problem: Problem;
}

type Problem = { readonly [key: string]: unknown };

/** Each read of the entry says one failure at most, in its own language or for all of it: the soonest time is the one that failed. */
export function allFailed(reads: readonly (EndTimed & { locale: string | null; publishUntilFailed?: Problem | null })[]): Failed[] {
  const found = new Map<string | null, Failed>();
  for (const read of reads) {
    if (!read.publishUntilFailed) continue;
    const end = endTimes(read, read.locale)[0] ?? null;
    const locale = end?.locale ?? null;
    if (!found.has(locale)) found.set(locale, { locale, at: end?.at ?? null, problem: read.publishUntilFailed });
  }
  return [...found.values()];
}

/** What a refused call says of an end time, or null for a refusal about something else. */
export function endRefusal(error: unknown): EndRefused | null {
  return isAroniaError(error) ? read(error.reason, error.fieldErrors, error.extensions) : null;
}

/** The same for the problem kept with an entry that couldn't be taken off the site. */
export function failedTakedown(problem: Problem | null | undefined): EndRefused | null {
  if (!problem) return null;
  const facts = problem["extensions"];
  return read(problem["reason"], Array.isArray(problem["errors"]) ? (problem["errors"] as ErrorLike[]) : [], typeof facts === "object" && facts !== null ? (facts as { [key: string]: unknown }) : problem);
}

/** Whether a publish was refused for its end time, or for another entry's: about all of it, and no fault of the writing. `asked`: with an end time in it. */
export function refusesEnd(error: unknown, asked: boolean): boolean {
  if (!isAroniaError(error)) return false;
  return OWN_REASONS.includes(error.reason ?? "") || (asked && endRefusal(error) !== null);
}
