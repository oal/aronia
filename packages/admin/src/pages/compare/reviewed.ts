// A review's Reviewed ticks (M24, docs/spec/13-admin.md#comparing-on-the-pages-m24): a reviewer's own notes on
// where they are, kept in this browser per person and changeset (`aronia:reviewed:{user}:{changeset}`), never sent to the
// host (an approval stays the only decision it stores). Each tick is bound to the entry's fingerprint (what the changeset's
// diff says of it, in an open changeset), so an edit clears that entry's tick and no other. Signing out forgets them all, as it
// does the recent entries.
import { useCallback, useState } from "react";
import type { EntryDiff } from "../changeset/decision.js";

const PREFIX = "aronia:reviewed";

function keyOf(user: string, changeset: string): string {
  return `${PREFIX}:${user}:${changeset}`;
}

/**
 * What the changeset does to an entry, as its diff says it: every changed value before and after, the structural changes,
 * who can read it and when it comes off the site. It comes from the diff and nothing else, the reading the person is shown and whose hash Approve sends, so
 * a tick holds only for changes that are in what gets approved. Conflicts don't count, as they don't in the content hash.
 */
export function entryFingerprint(entry: Pick<EntryDiff, "created" | "parts" | "changes" | "visibility" | "publishUntil">): string {
  const text = JSON.stringify([entry.created, entry.parts.map((p) => [p.locale, p.changes]), entry.changes, entry.visibility ?? null, ...(entry.publishUntil ? [entry.publishUntil] : [])]);
  return `${text.length.toString(36)}-${digest(text)}`;
}

/** A 64-bit digest (two FNV-1a passes) that keeps what is stored short. It guards against an edit, not against anyone. */
function digest(text: string): string {
  let a = 0x811c9dc5;
  let b = 0x9e3779b9;
  for (let i = 0; i < text.length; i++) {
    const code = text.charCodeAt(i);
    a = Math.imul(a ^ code, 0x01000193);
    b = Math.imul(b ^ code, 0x85ebca6b);
    b ^= b >>> 13;
  }
  return (a >>> 0).toString(36) + (b >>> 0).toString(36);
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
