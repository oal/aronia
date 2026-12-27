// The entry's drawer as a person left it (docs/spec/13-admin.md#the-drawer): open or closed where it stands beside the
// page, and its tab, kept in this browser per signed-in user (`aronia:drawer:{user}`). It names no content, so signing
// out keeps it, as it keeps the panel's.

export type DrawerTab = "fields" | "problems" | "details" | "history";

export interface DrawerChoice {
  open: boolean;
  tab: DrawerTab;
}

const TABS: readonly DrawerTab[] = ["fields", "problems", "details", "history"];

/** Before the person has chosen anything: closed, so the page has the stage. */
const FIRST: DrawerChoice = { open: false, tab: "fields" };

const keyOf = (user: string | null) => `aronia:drawer:${user ?? "-"}`;

/** The drawer as the person left it (the first time, or without storage: closed, on Fields). */
export function readDrawer(user: string | null): DrawerChoice {
  try {
    const kept: unknown = JSON.parse(localStorage.getItem(keyOf(user)) ?? "null");
    if (typeof kept !== "object" || kept === null) return FIRST;
    const { open, tab } = kept as { open?: unknown; tab?: unknown };
    return { open: open === true, tab: TABS.find((known) => known === tab) ?? FIRST.tab };
  } catch {
    return FIRST;
  }
}

export function writeDrawer(user: string | null, choice: DrawerChoice): void {
  try {
    localStorage.setItem(keyOf(user), JSON.stringify(choice));
  } catch {
    // Without storage the choice lasts until the page loads again.
  }
}
