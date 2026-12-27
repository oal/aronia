// The frame's panel as a person left it (docs/spec/13-admin.md#structure): open or closed where it stands beside the
// page, and its tab, kept in this browser per signed-in user (`aronia:panel:{user}`). It names no content, so signing out
// keeps it, as it keeps the arrangement of a write mode type.

export type PanelTab = "site" | "today" | "assistant";

export interface PanelChoice {
  open: boolean;
  tab: PanelTab;
}

const TABS: readonly PanelTab[] = ["site", "today", "assistant"];

/** Before the person has chosen anything: open, on the site. */
const FIRST: PanelChoice = { open: true, tab: "site" };

const keyOf = (user: string | null) => `aronia:panel:${user ?? "-"}`;

/** The panel as the person left it (the first time, or without storage: open on Site). */
export function readPanel(user: string | null): PanelChoice {
  try {
    const kept: unknown = JSON.parse(localStorage.getItem(keyOf(user)) ?? "null");
    if (typeof kept !== "object" || kept === null) return FIRST;
    const { open, tab } = kept as { open?: unknown; tab?: unknown };
    return { open: open !== false, tab: TABS.find((known) => known === tab) ?? FIRST.tab };
  } catch {
    return FIRST;
  }
}

export function writePanel(user: string | null, choice: PanelChoice): void {
  try {
    localStorage.setItem(keyOf(user), JSON.stringify(choice));
  } catch {
    // Without storage the choice lasts until the page loads again.
  }
}
