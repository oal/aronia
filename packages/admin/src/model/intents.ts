// What a person was doing when the core asked them to step up (an approval, a destructive run, a form in People or for a passkey), kept in this
// tab's sessionStorage until they come back (../stepUp.ts has the round trip). It is that person's own: it names them, whoever
// else signs in on the tab gets nothing, and signing out forgets it all. Never keep a secret or a confirm token here.

/** Where each kind is kept. A new kind is a line here, so signing out forgets it too. */
const KEYS = {
  approve: "aronia:approve-intent",
  run: "aronia:job-intent",
  people: "aronia:people-intent",
  passkeys: "aronia:passkeys-intent",
  plan: "aronia:plan-intent",
} as const;

export type IntentKind = keyof typeof KEYS;

/** How long an intent stays good: the step-up page's own window is minutes. */
export const INTENT_LIFETIME_MS = 15 * 60_000;

function newNonce(): string {
  const bytes = new Uint8Array(16);
  crypto.getRandomValues(bytes);
  return Array.from(bytes, (b) => b.toString(16).padStart(2, "0")).join("");
}

/** What was kept, with the user whose it is, the nonce that names it and when it was kept. */
export type Kept<T> = T & { owner: string; nonce: string; at: number };

/** Keeps `what` for the user `owner` (replacing any earlier one of its kind) and returns it with its nonce. Without an owner nothing is kept. */
export function keepIntent<T extends object>(kind: IntentKind, owner: string | null, what: T, now: number = Date.now()): Kept<T> {
  const intent = { ...what, owner: owner ?? "", nonce: newNonce(), at: now };
  try {
    if (owner) sessionStorage.setItem(KEYS[kind], JSON.stringify(intent));
    else sessionStorage.removeItem(KEYS[kind]);
  } catch {
    // Storage may be unavailable (a private window): coming back, the person starts again by hand.
  }
  return intent;
}

/**
 * What the nonce names, when it is this tab's, still recent and `user`'s own; else null. It is cleared either way, so a nonce
 * acts at most once: call it only once the session says who is signed in (useResume does). The caller checks the shape of the rest.
 */
export function takeKept(kind: IntentKind, user: string | null, nonce: string, now: number = Date.now()): Kept<{ readonly [name: string]: unknown }> | null {
  let stored: unknown = null;
  try {
    const text = sessionStorage.getItem(KEYS[kind]);
    sessionStorage.removeItem(KEYS[kind]);
    stored = text ? JSON.parse(text) : null;
  } catch {
    return null;
  }
  if (typeof stored !== "object" || stored === null) return null;
  const o = stored as Record<string, unknown>;
  const { owner, at } = o;
  if (!user || owner !== user || o["nonce"] !== nonce || typeof at !== "number") return null;
  if (now - at > INTENT_LIFETIME_MS || at > now + 60_000) return null;
  return { ...o, owner: user, nonce, at };
}

/** Forgets everything the tab was keeping over a step-up (on sign-out): what was typed and chosen was the person's own. */
export function forgetIntents(): void {
  try {
    for (const key of Object.values(KEYS)) sessionStorage.removeItem(key);
  } catch {
    // Without storage nothing was kept.
  }
}
