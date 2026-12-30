// The palette's Recent group (docs/spec/13-admin.md#structure): the entries a person opened lately, kept in this
// browser per signed-in user (`aronia:recent:{user}`) and dropped on sign-out, so the next person on a shared machine
// never sees them. Each remembers the layer it was opened in (a changeset, or null for the shared draft): an entry
// created in a changeset exists only there, so the palette opens it there again.

/** An entry opened lately, for the palette's Recent group. */
export interface RecentEntry {
  id: string;
  title: string | null;
  type: string;
  locale: string | null;
  /** The changeset it was opened in; null for the shared draft. */
  changeset: string | null;
}

const PREFIX = "aronia:recent";
export const RECENT_MAX = 8;

function keyOf(user: string): string {
  return `${PREFIX}:${user}`;
}

function isRecent(value: unknown): value is RecentEntry {
  if (typeof value !== "object" || value === null) return false;
  const r = value as Record<string, unknown>;
  return (
    typeof r["id"] === "string" &&
    typeof r["type"] === "string" &&
    (r["title"] === null || typeof r["title"] === "string") &&
    (r["locale"] === null || typeof r["locale"] === "string") &&
    (r["changeset"] === null || typeof r["changeset"] === "string")
  );
}

/** The user's recent entries, most recent first (none without storage or a user). */
export function readRecent(user: string | null): RecentEntry[] {
  if (user === null) return [];
  try {
    const raw = localStorage.getItem(keyOf(user));
    const parsed: unknown = raw ? JSON.parse(raw) : [];
    return Array.isArray(parsed) ? parsed.filter(isRecent).slice(0, RECENT_MAX) : [];
  } catch {
    return [];
  }
}

/** Remembers an entry the user opened (the editor calls it), most recent first; once per entry and layer. */
export function rememberRecent(user: string | null, entry: RecentEntry): void {
  if (user === null) return;
  try {
    const next = [entry, ...readRecent(user).filter((r) => r.id !== entry.id || r.changeset !== entry.changeset)].slice(0, RECENT_MAX);
    localStorage.setItem(keyOf(user), JSON.stringify(next));
  } catch {
    // Storage may be off (a private window): nothing is remembered.
  }
}

/** Drops an entry's row for one layer: it has nothing there any more. */
export function dropRecent(user: string | null, id: string, changeset: string | null): void {
  if (user === null) return;
  try {
    localStorage.setItem(keyOf(user), JSON.stringify(readRecent(user).filter((r) => r.id !== id || r.changeset !== changeset)));
  } catch {
    // Without storage there is nothing to drop.
  }
}

/** Forgets every user's recent entries in this browser (on sign-out), and the list kept before it was per user. */
export function forgetRecent(): void {
  try {
    const keys: string[] = [];
    for (let i = 0; i < localStorage.length; i++) {
      const key = localStorage.key(i);
      if (key !== null && (key === PREFIX || key.startsWith(`${PREFIX}:`))) keys.push(key);
    }
    for (const key of keys) localStorage.removeItem(key);
  } catch {
    // Without storage there is nothing to forget.
  }
}
