// What a person asked for before the host sent them to step up (an approval, a destructive run), kept in this tab's
// sessionStorage until they come back. Each is written and taken where it is used; signing out forgets them all.

export const APPROVE_INTENT_KEY = "aronia:approve-intent";
export const RUN_INTENT_KEY = "aronia:job-intent";

/** Forgets what the tab was going to do after stepping up (on sign-out): the comment or input was the person's own. */
export function forgetIntents(): void {
  try {
    sessionStorage.removeItem(APPROVE_INTENT_KEY);
    sessionStorage.removeItem(RUN_INTENT_KEY);
  } catch {
    // Without storage nothing was kept.
  }
}
