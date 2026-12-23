// The step-up round trip, shared by every page the core asks for one (docs/spec/09-security.md#approvals): approving, a
// destructive job, and People. What the person was doing is kept in this tab's sessionStorage under a random nonce, and the
// return URL carries the nonce alone, so a link this tab never made does nothing. Never keep a secret or a confirm token
// in it: the page asks for a new one when the person comes back. Whether a step-up is needed is the core's to say.
import { useEffect, useRef } from "react";
import { isAroniaError } from "@aronia-cms/client";

/** How long an intent stays good: the step-up page's own window is minutes. */
export const INTENT_LIFETIME_MS = 15 * 60_000;

function newNonce(): string {
  const bytes = new Uint8Array(16);
  crypto.getRandomValues(bytes);
  return Array.from(bytes, (b) => b.toString(16).padStart(2, "0")).join("");
}

/** What was kept, with the nonce that names it and when it was kept. */
export type Kept<T> = T & { nonce: string; at: number };

/** Keeps `what` under `key` in this tab (replacing any earlier one) and returns it with its nonce. */
export function keepIntent<T extends object>(key: string, what: T, now: number = Date.now()): Kept<T> {
  const intent = { ...what, nonce: newNonce(), at: now };
  try {
    sessionStorage.setItem(key, JSON.stringify(intent));
  } catch {
    // Storage may be unavailable (a private window): coming back, the person starts again by hand.
  }
  return intent;
}

/**
 * What the nonce names, when it is this tab's and still recent; else null. It is cleared either way, so a nonce acts at
 * most once. The caller checks the shape of the rest.
 */
export function takeKept(key: string, nonce: string, now: number = Date.now()): Kept<{ readonly [name: string]: unknown }> | null {
  let stored: unknown = null;
  try {
    const text = sessionStorage.getItem(key);
    sessionStorage.removeItem(key);
    stored = text ? JSON.parse(text) : null;
  } catch {
    return null;
  }
  if (typeof stored !== "object" || stored === null) return null;
  const o = stored as Record<string, unknown>;
  const at = o["at"];
  if (o["nonce"] !== nonce || typeof at !== "number") return null;
  if (now - at > INTENT_LIFETIME_MS || at > now + 60_000) return null;
  return { ...o, nonce, at };
}

/** The step-up page a refusal names, when a step-up is what it asks for; else null. */
export function stepUpLink(error: unknown): string | null {
  if (!isAroniaError(error, "refused") || error.reason !== "stepUpRequired") return null;
  const link = error.extensions["stepUp"];
  return typeof link === "string" ? link : null;
}

/**
 * The step-up page the problem names, coming back with `?resume=<nonce>` (and nothing else of the intent): to the page
 * the problem names, or to `back` (a path under the host, with its query: the compare route's).
 */
export function stepUpWithResume(stepUp: string, nonce: string, origin: string, back: string | null = null): string {
  const url = new URL(stepUp, origin);
  const named = url.searchParams.get("return") ?? "/admin/";
  const [path, query] = (back ?? named.split("?")[0] ?? "/admin/").split("?");
  const params = new URLSearchParams(back === null ? "" : (query ?? ""));
  params.delete("resume");
  params.set("resume", nonce);
  url.searchParams.set("return", `${path}?${params.toString()}`);
  return url.pathname + url.search;
}

/** Runs `act` once with the address's `resume` nonce, as soon as the page is `ready` for it. */
export function useResume(resume: string | null, ready: boolean, act: (nonce: string) => void) {
  const done = useRef(false);
  const latest = useRef(act);
  latest.current = act;
  useEffect(() => {
    if (resume === null || !ready || done.current) return;
    done.current = true;
    latest.current(resume);
  }, [resume, ready]);
}
