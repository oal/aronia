// Where this tab's edits go (docs/spec/13-admin.md#where-edits-go), as the browser keeps it: per tab, in
// sessionStorage, so a reload keeps it and signing out forgets it.

const WORKING_KEY = "aronia:working-in";

/** The changeset this tab worked in when it was last left, or null for the shared draft (or without storage). */
export function readWorkingIn(): string | null {
  try {
    return sessionStorage.getItem(WORKING_KEY);
  } catch {
    return null;
  }
}

/** Remembers where this tab's edits go (null: the shared draft). Without storage it lasts until the page reloads. */
export function writeWorkingIn(changeset: string | null): void {
  try {
    if (changeset === null) sessionStorage.removeItem(WORKING_KEY);
    else sessionStorage.setItem(WORKING_KEY, changeset);
  } catch {
    // Kept in memory only.
  }
}

/** Forgets the tab's changeset (on sign-out): the next sign-in starts in the shared draft. */
export function forgetWorkingIn(): void {
  writeWorkingIn(null);
}

/**
 * The states in which a changeset is finished: it takes no edits and never will again. The admin doesn't bring a tab
 * back into one when it starts or follows an address; any other state (in review, approved, scheduled, failed) stays.
 */
export const FINISHED_STATES: readonly string[] = ["published", "abandoned"];
