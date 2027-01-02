// The frame's panel as a person left it (docs/spec/13-admin.md#structure): open or closed where it stands beside the
// page, and its tab, kept in this browser per signed-in user (`aronia:panel:{user}`). It names no content, so signing out
// keeps it, as it keeps the drawer's.

export type PanelTab = "site" | "today" | "comments" | "assistant";

export interface PanelChoice {
  open: boolean;
  tab: PanelTab;
}

const TABS: readonly PanelTab[] = ["site", "today", "comments", "assistant"];

/** Before the person has chosen anything: open, on the site. */
export const FIRST_PANEL: PanelChoice = { open: true, tab: "site" };

const keyOf = (user: string | null) => `aronia:panel:${user ?? "-"}`;

/** The panel as the person left it, or null the first time (and without storage). */
export function readPanel(user: string | null): PanelChoice | null {
  try {
    const kept: unknown = JSON.parse(localStorage.getItem(keyOf(user)) ?? "null");
    if (typeof kept !== "object" || kept === null) return null;
    const { open, tab } = kept as { open?: unknown; tab?: unknown };
    return { open: open !== false, tab: TABS.find((known) => known === tab) ?? FIRST_PANEL.tab };
  } catch {
    return null;
  }
}

export function writePanel(user: string | null, choice: PanelChoice): void {
  try {
    localStorage.setItem(keyOf(user), JSON.stringify(choice));
  } catch {
    // Without storage the choice lasts until the page loads again.
  }
}
