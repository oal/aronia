// What changed in a changeset since it was last reviewed (docs/spec/13-admin.md#comparing-on-the-pages-m24): which entries, their changes
// from what the reviewer read, and which of an entry's changes are among them. `changesets.diff` says what was read (`since`);
// what it doesn't say was read counts as changed. Holds no rule.
import { useMemo } from "react";
import { useIsMe } from "../../app.js";
import { listEntryChanges, type EntryChange } from "../../model/changes.js";
import { topField } from "../../model/diff.js";
import type { FormModel } from "../../model/form.js";
import type { EntryDiff, LoadedDiff } from "../changeset/decision.js";
import type { SinceShow } from "../compare/search.js";
import type { ReviewRow } from "./entries.js";

/** Whether an entry has something the earlier reviewer isn't known to have read. */
export function changedSince(entry: Pick<EntryDiff, "since">): boolean {
  const { since } = entry;
  return !since || !since.read || since.around || since.parts.length > 0;
}

/** The entry with only what changed since: from what the reviewer read to the draft now. One they didn't read stays whole. */
export function sinceDiff(entry: EntryDiff): EntryDiff {
  const { since } = entry;
  if (!since?.read) return entry;
  const conflicts = (locale: string | null) => entry.parts.find((p) => p.locale === locale)?.conflicts ?? [];
  return { ...entry, created: false, parts: since.parts.map((p) => ({ locale: p.locale, changes: p.changes, conflicts: conflicts(p.locale) })), changes: since.around ? entry.changes : [], visibility: since.around ? (entry.visibility ?? null) : null, publishUntil: since.around ? (entry.publishUntil ?? null) : null };
}

const inside = (path: string, outer: string) => path === outer || (path.startsWith(outer) && /^[.[#]/.test(path.slice(outer.length)));

/** Whether two changes of a field are of the same place in the draft as it is now (or of the same text taken out of it). */
function samePlace(a: EntryChange, b: EntryChange): boolean {
  if (a.kind === "field" || b.kind === "field") return inside(a.path, b.path) || inside(b.path, a.path);
  if (a.path !== b.path) return false;
  if (a.after !== undefined && b.after !== undefined) return a.after.text === b.after.text && a.after.occurrence === b.after.occurrence;
  if (a.afterComponent !== undefined || b.afterComponent !== undefined) return a.afterComponent === b.afterComponent;
  return a.after === undefined && b.after === undefined && a.before !== undefined && a.before.text === b.before?.text;
}

export interface SinceMarks {
  /** The keys of the entry's changes that are new since. */
  keys: ReadonlySet<string>;
  /** Fields changed since that are as published again, so the entry's changes no longer have them. */
  back: readonly string[];
}

const NONE: SinceMarks = { keys: new Set(), back: [] };

/**
 * Which of an entry's `changes` (against what is published) are new since. One that can't be placed marks its whole field: what
 * wasn't read is never left unmarked. None for an entry that wasn't read at all, which says so once.
 */
export function sinceMarks(entry: EntryDiff, changes: readonly EntryChange[], model: FormModel): SinceMarks {
  if (!entry.since?.read) return NONE;
  const read = sinceDiff(entry);
  const keys = new Set<string>();
  const back = new Set<string>();
  for (const change of listEntryChanges(read, model)) {
    if (change.part < 0) {
      for (const c of changes) if (c.part < 0) keys.add(c.key);
      continue;
    }
    const locale = read.parts[change.part]?.locale ?? null;
    const field = topField(change.path);
    const here = changes.filter((c) => c.part >= 0 && (entry.parts[c.part]?.locale ?? null) === locale && topField(c.path) === field);
    const same = here.filter((c) => samePlace(c, change));
    for (const c of same.length > 0 ? same : here) keys.add(c.key);
    if (here.length === 0) back.add(field);
  }
  return { keys, back: [...back] };
}

export interface SinceReview {
  kind: string;
  by: NonNullable<LoadedDiff["since"]>["by"];
  at: string;
  /** This person did it. */
  mine: boolean;
  /** The content is exactly what they read. */
  same: boolean;
  removed: NonNullable<LoadedDiff["since"]>["removed"];
  /** The entries with something new since. */
  changed: ReadonlySet<string>;
  /** What the review shows of them. */
  show: SinceShow;
}

/**
 * The review it is compared with, and what to show: what the address says, else only what changed to the person who did that
 * review, and everything to anyone else, who has read nothing of it. Null when nothing in it is known to have been read.
 */
export function useSinceReview(loaded: LoadedDiff, rows: readonly ReviewRow[], search: { show?: SinceShow | undefined; entry?: string | undefined }, on: boolean): SinceReview | null {
  const isMe = useIsMe();
  return useMemo(() => {
    const { since } = loaded;
    if (!on || !since) return null;
    const changed = new Set(rows.filter((r) => !r.unreadable && (r.diff === null || changedSince(r.diff))).map((r) => r.id));
    const mine = isMe(since.by);
    const elsewhere = search.entry !== undefined && rows.some((r) => r.id === search.entry) && !changed.has(search.entry);
    const show = changed.size === 0 ? "all" : (search.show ?? (mine && !elsewhere ? "changed" : "all"));
    return { kind: since.kind, by: since.by, at: since.at, mine, same: since.contentHash === loaded.contentHash, removed: since.removed, changed, show };
  }, [loaded, rows, search.show, search.entry, on, isMe]);
}
