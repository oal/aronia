// Text whose changeset closed before it was saved (docs/spec/13-admin.md#saving): kept in this browser per signed-in user,
// entry and language until it is saved, so a reload doesn't lose it. Dropped on sign-out, as Find's recent entries are.
import type { KeptChange } from "./patch.js";

/** What happened to the changeset the text was written in. `sent`: it was sent for approval without the entry. `picture`: that, for a picture described from it. `unread`: it can't be read, so nothing is written there yet. `moved`: the entry moved into it, or into one the person can't open (`movedAway`), or to the shared draft (`movedOut`), while it was open. `live`: it was published, with everything the person wrote. `only`, `onlyShared`: the entry was opened there, as nothing else has it. */
export type ClosedBy = "published" | "scheduled" | "abandoned" | "takenOut" | "closed" | "sent" | "picture" | "unread" | "moved" | "movedAway" | "movedOut" | "live" | "only" | "onlyShared";

/** The changeset the text was written in, for the notice about it. */
export interface CameFrom {
  id: string;
  title: string | null;
  by: ClosedBy;
}

export interface KeptText {
  changes: KeptChange[];
  from: CameFrom;
}

const PREFIX = "aronia:unsaved:";
const keyOf = (user: string, entry: string, locale: string | null) => `${PREFIX}${user}:${entry}:${locale ?? ""}`;

export function keepText(user: string | null, entry: string, locale: string | null, text: KeptText): void {
  if (user === null) return;
  try {
    localStorage.setItem(keyOf(user, entry, locale), JSON.stringify(text));
  } catch {
    // Storage may be off or full: the text is still on the screen.
  }
}

export function readText(user: string | null, entry: string, locale: string | null): KeptText | null {
  if (user === null) return null;
  try {
    const kept = JSON.parse(localStorage.getItem(keyOf(user, entry, locale)) ?? "null") as KeptText | null;
    return kept !== null && Array.isArray(kept.changes) && typeof kept.from?.id === "string" ? kept : null;
  } catch {
    return null;
  }
}

export function dropText(user: string | null, entry: string, locale: string | null): void {
  if (user === null) return;
  try {
    localStorage.removeItem(keyOf(user, entry, locale));
  } catch {
    // Without storage there is nothing to drop.
  }
}

/** Forgets every user's kept text in this browser (on sign-out). */
export function forgetTexts(): void {
  try {
    for (const key of Object.keys(localStorage)) if (key.startsWith(PREFIX)) localStorage.removeItem(key);
  } catch {
    // Without storage there is nothing to forget.
  }
}
