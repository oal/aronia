// The compare route's Reviewed ticks (M24, docs/spec/13-admin.md#comparing-on-the-pages-m24): a reviewer's own notes on
// where they are, kept in this browser per person and changeset (`aronia:reviewed:{user}:{changeset}`), never sent to the
// host (an approval stays the only decision it stores). Each tick is bound to the entry's fingerprint (its parts'
// revisions in an open changeset), so an edit clears that entry's tick and no other. Signing out forgets them all, as it
// does the recent entries.
import { useCallback, useState } from "react";

const PREFIX = "aronia:reviewed";

function keyOf(user: string, changeset: string): string {
  return `${PREFIX}:${user}:${changeset}`;
}

/** An open changeset's entry as changesets.get gives it: the parts it changes, with their revisions. */
export interface FingerprintSource {
  parts: readonly { locale: string | null; revision: number }[];
  changes?: readonly { kind: string; locale: string | null }[];
}

/**
 * What an entry is in the changeset now: its parts' revisions (each part's locale and revision, in order) and its
 * structural changes; any edit to it in the changeset changes it.
 */
export function entryFingerprint(entry: FingerprintSource): string {
  const parts = entry.parts.map((p) => `${p.locale ?? "-"}@${p.revision}`).sort();
  const changes = (entry.changes ?? []).map((c) => `${c.kind}:${c.locale ?? "-"}`).sort();
  return [...parts, ...changes].join(",");
}

/** A person's ticks on a changeset: entry id to the fingerprint it was ticked at. */
export type Ticks = Readonly<Record<string, string>>;

/** The ticks kept for a person and changeset: entry id to the fingerprint it was ticked at (none without storage). */
export function readReviewed(user: string | null, changeset: string): Record<string, string> {
  if (user === null) return {};
  try {
    const raw = localStorage.getItem(keyOf(user, changeset));
    const parsed: unknown = raw ? JSON.parse(raw) : {};
    if (typeof parsed !== "object" || parsed === null || Array.isArray(parsed)) return {};
    const out: Record<string, string> = {};
    for (const [entry, fingerprint] of Object.entries(parsed as Record<string, unknown>)) if (typeof fingerprint === "string") out[entry] = fingerprint;
    return out;
  } catch {
    return {};
  }
}

/** Ticks an entry at its fingerprint, or takes the tick away (null). */
export function writeReviewed(user: string | null, changeset: string, entry: string, fingerprint: string | null): Record<string, string> {
  const next = { ...readReviewed(user, changeset) };
  if (fingerprint === null) delete next[entry];
  else next[entry] = fingerprint;
  if (user === null) return next;
  try {
    if (Object.keys(next).length === 0) localStorage.removeItem(keyOf(user, changeset));
    else localStorage.setItem(keyOf(user, changeset), JSON.stringify(next));
  } catch {
    // Without storage the ticks last as long as the page.
  }
  return next;
}

/** Whether an entry is ticked as it is now: ticked, at the fingerprint it has. */
export function isReviewed(ticks: Readonly<Record<string, string>>, entry: string, fingerprint: string): boolean {
  return ticks[entry] === fingerprint;
}

/** Forgets every person's ticks in this browser (on sign-out). */
export function forgetReviewed(): void {
  try {
    const keys: string[] = [];
    for (let i = 0; i < localStorage.length; i++) {
      const key = localStorage.key(i);
      if (key !== null && key.startsWith(`${PREFIX}:`)) keys.push(key);
    }
    for (const key of keys) localStorage.removeItem(key);
  } catch {
    // Without storage there is nothing to forget.
  }
}

/** The ticks for a person and changeset, and a way to set one. */
export function useReviewed(user: string | null, changeset: string) {
  const [key, setKey] = useState(`${user ?? ""}|${changeset}`);
  const [ticks, setTicks] = useState(() => readReviewed(user, changeset));
  const now = `${user ?? ""}|${changeset}`;
  if (key !== now) {
    setKey(now);
    setTicks(readReviewed(user, changeset));
  }
  const set = useCallback((entry: string, fingerprint: string, reviewed: boolean) => setTicks(writeReviewed(user, changeset, entry, reviewed ? fingerprint : null)), [user, changeset]);
  return { ticks, set };
}
