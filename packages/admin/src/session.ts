// The page's session (ADR 0025): the host's sign-in pages keep the session in an HttpOnly cookie; the page asks
// POST /auth/session/token for a short-lived bearer token bound to it, refreshes it before it expires, and signs
// out through POST /auth/signout with the session's CSRF value. Without a session it goes to /auth/signin?return=.
import { forgetReviewed } from "./pages/compare/reviewed.js";
import { forgetConversations, forgetConversationsHere } from "./assistant/conversation.js";
import { forgetIntents } from "./model/intents.js";
import { forgetTexts } from "./model/keptText.js";
import { forgetRecent } from "./model/recent.js";
import { forgetWorkingIn } from "./model/workingIn.js";

/** Who is signed in, as the session token answer says. */
export interface SessionUser {
  id: string;
  name: string | null;
  email: string | null;
}

/** The session's sign-in and step-up, as the session token answer says. */
export interface SessionInfo {
  method: string;
  authenticatedAt: string;
  steppedUpAt: string | null;
  stepUpUntil: string | null;
}

/** POST /auth/session/token's answer. */
export interface SessionToken {
  accessToken: string;
  expiresAt: number;
  csrf: string;
  user: SessionUser;
  session: SessionInfo;
}

/** What the session needs from the browser (a test passes fakes). */
export interface SessionEnvironment {
  fetch: typeof fetch;
  now: () => number;
  /** Where the browser is (path and query), to come back to after signing in. */
  location: () => string;
  /** Sends the browser somewhere else. */
  navigate: (url: string) => void;
  /**
   * Takes the page down before it goes elsewhere because it is no longer its person's: the forms with what is typed in
   * them, and everything read. Nothing asks about what isn't saved, since nobody here can save it.
   */
  drop?: () => void;
}

/** The browser's own environment. */
export function browserEnvironment(): SessionEnvironment {
  return {
    fetch: globalThis.fetch.bind(globalThis),
    now: () => Date.now(),
    location: () => window.location.pathname + window.location.search,
    navigate: (url) => window.location.assign(url),
  };
}

/** The sign-in page, back to <paramref name="returnTo"/> afterwards. */
export function signInUrl(returnTo: string): string {
  return `/auth/signin?return=${encodeURIComponent(returnTo)}`;
}

/** The step-up page, back to <paramref name="returnTo"/> afterwards (a problem's stepUp link carries its own). */
export function stepUpUrl(returnTo: string): string {
  return `/auth/step-up?return=${encodeURIComponent(returnTo)}`;
}

/** Thrown when the browser has no session: it is on its way to the sign-in page. */
export class SignInRequired extends Error {
  override readonly name = "SignInRequired";
}

function str(value: unknown): string | null {
  return typeof value === "string" ? value : null;
}

/** Tells the browser's other tabs that the person signed out (they share the session's cookie). */
const SIGNED_OUT_CHANNEL = "aronia:signed-out";

/** Reads the token answer defensively. */
export function parseSessionToken(body: unknown, now: number): SessionToken | null {
  if (typeof body !== "object" || body === null) return null;
  const o = body as Record<string, unknown>;
  const user = typeof o["user"] === "object" && o["user"] !== null ? (o["user"] as Record<string, unknown>) : {};
  const session = typeof o["session"] === "object" && o["session"] !== null ? (o["session"] as Record<string, unknown>) : {};
  const token = str(o["access_token"]);
  const expiresIn = typeof o["expires_in"] === "number" ? o["expires_in"] : null;
  const id = str(user["id"]);
  if (token === null || expiresIn === null || id === null) return null;
  return {
    accessToken: token,
    expiresAt: now + expiresIn * 1000,
    csrf: str(o["csrf"]) ?? "",
    user: { id, name: str(user["name"]), email: str(user["email"]) },
    session: {
      method: str(session["method"]) ?? "",
      authenticatedAt: str(session["authenticatedAt"]) ?? "",
      steppedUpAt: str(session["steppedUpAt"]),
      stepUpUntil: str(session["stepUpUntil"]),
    },
  };
}

/** How long before a token expires it is refreshed. */
export const REFRESH_MARGIN_MS = 60_000;

/**
 * The page's session: one token at a time, refreshed when it is within a minute of expiring (or when a call answers
 * 401), shared by concurrent callers. Never stored anywhere but memory. It is one person's for the page's life: when they
 * sign out in another tab, or a new token turns out to be somebody else's (the tab slept meanwhile), the page is dropped
 * and loads again, and nothing it was about to send goes out as the next person.
 */
export class Session {
  private current: SessionToken | null = null;
  private pending: Promise<SessionToken> | null = null;
  /** Whose page this is: the first token's user, kept when the session ends. */
  private owner: string | null = null;
  /** The page was dropped: no token is given any more. */
  private over = false;
  private channel: BroadcastChannel | null = null;
  private readonly listeners = new Set<() => void>();

  constructor(private readonly env: SessionEnvironment) {}

  /** The latest token answer (null before the first). */
  get info(): SessionToken | null {
    return this.current;
  }

  /** Called whenever the token answer changes (a new token, a step-up shown in it). */
  subscribe(listener: () => void): () => void {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  }

  /** A bearer token that is good for at least another minute. */
  async token(): Promise<string> {
    const current = this.current;
    if (current !== null && current.expiresAt - REFRESH_MARGIN_MS > this.env.now()) return current.accessToken;
    return (await this.refresh()).accessToken;
  }

  /** Asks for a new token now (concurrent callers share one request). */
  refresh(): Promise<SessionToken> {
    this.pending ??= this.fetchToken().finally(() => {
      this.pending = null;
    });
    return this.pending;
  }

  /**
   * Hears another tab's sign-out, and tells the others of this one's; returns the end of it. The page's own session does
   * (`main.tsx`); without it a tab finds out at its next call.
   */
  followSignOut(): () => void {
    if (typeof BroadcastChannel === "undefined") return () => undefined;
    const channel = new BroadcastChannel(SIGNED_OUT_CHANNEL);
    channel.onmessage = () => this.end(signInUrl("/admin/"));
    this.channel = channel;
    return () => {
      channel.close();
      if (this.channel === channel) this.channel = null;
    };
  }

  /** The page is no longer its person's: what this tab keeps for them goes, then the page itself. */
  private end(url: string): void {
    if (this.over) return;
    this.over = true;
    this.current = null;
    forgetWorkingIn();
    forgetIntents();
    forgetConversationsHere();
    this.env.drop?.();
    this.env.navigate(url);
  }

  private async fetchToken(): Promise<SessionToken> {
    if (this.over) throw new SignInRequired("Signed out.");
    const response = await this.env.fetch("/auth/session/token", { method: "POST", credentials: "same-origin", headers: { accept: "application/json" } });
    if (response.status === 401) {
      this.current = null;
      this.env.navigate(signInUrl(this.env.location()));
      throw new SignInRequired("Signing in…");
    }
    const parsed = response.ok ? parseSessionToken(await response.json(), this.env.now()) : null;
    if (parsed === null) throw new Error(`The session token request answered ${response.status}.`);
    if (this.owner !== null && parsed.user.id !== this.owner) this.end(this.env.location());
    // Dropped now, or while the answer was on its way (another tab signed out).
    if (this.over) throw new SignInRequired("Somebody else signed in.");
    this.owner = parsed.user.id;
    this.current = parsed;
    for (const listener of this.listeners) listener();
    return parsed;
  }

  /**
   * Signs out: what this browser remembers for the person goes first (Find's recent entries, text not saved yet, the review's Reviewed ticks, the changeset the
   * tab works in, what it kept over a step-up, the assistant's conversations), then the host ends the session and expires its tokens, and the browser goes to the sign-in page.
   */
  async signOut(): Promise<void> {
    forgetRecent();
    forgetTexts();
    forgetReviewed();
    forgetWorkingIn();
    forgetIntents();
    forgetConversations();
    const csrf = this.current?.csrf ?? (await this.refresh()).csrf;
    const response = await this.env.fetch("/auth/signout", {
      method: "POST",
      credentials: "same-origin",
      headers: { "content-type": "application/json" },
      body: JSON.stringify({ csrf }),
    });
    if (!response.ok) throw new Error(`Signing out answered ${response.status}.`);
    this.channel?.postMessage("signed out");
    this.current = null;
    for (const listener of this.listeners) listener();
    this.env.navigate(signInUrl("/admin/"));
  }
}
